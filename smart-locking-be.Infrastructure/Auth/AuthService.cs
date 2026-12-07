using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using smart_locking_be.Application.DTOs.Auth;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;
using System.Net.Mail;
using System.Text.RegularExpressions;

namespace smart_locking_be.Infrastructure.Auth;

public sealed class AuthService(
    ApplicationDbContext dbContext,
    IPasswordHashService passwordHashService,
    ITokenHashService tokenHashService,
    IJwtTokenService jwtTokenService,
    IOtpService otpService,
    IConfiguration configuration) : IAuthService
{
    private static readonly Regex PhonePattern = new("^0[0-9]{9}$", RegexOptions.Compiled);
    private const string CurrentTermsVersion = "1.0";
    private const string CurrentPrivacyVersion = "1.0";
    private const string InvalidCredentialsMessage = "Invalid credentials.";

    public async Task<IReadOnlyCollection<RegistrationLockerResponse>> GetRegistrationLockersAsync(
        CancellationToken cancellationToken) =>
        await dbContext.OperationalLockers()
            .AsNoTracking()
            .OrderBy(locker => locker.Code)
            .Select(locker => new RegistrationLockerResponse(locker.Id, locker.Code, locker.Address))
            .ToListAsync(cancellationToken);

    public async Task<AuthTokenResponse> RegisterAsync(
        RegisterRequest request,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        string? email = NormalizeEmail(request.Email);
        if (!IsValidEmail(email))
        {
            throw BadRequestException.For("email", "Email is required and must be valid.");
        }
        string phoneNumber = NormalizePhone(request.PhoneNumber)
            ?? throw BadRequestException.For("phoneNumber", "Phone number is required.");

        if (!PhonePattern.IsMatch(phoneNumber))
        {
            throw BadRequestException.For("phoneNumber", "Phone number must contain 10 digits and start with 0.");
        }

        if (request.Password.Length < 8)
        {
            throw BadRequestException.For("password", "Password must contain at least 8 characters.");
        }

        ValidateConsent(request);

        string fullName = request.FullName.Trim();
        if (string.IsNullOrWhiteSpace(fullName) || fullName.Length > 150)
        {
            throw BadRequestException.For("fullName", "Full name must contain between 1 and 150 characters.");
        }

        bool exists = await dbContext.Users.AnyAsync(user =>
            (email != null && user.Email == email) || user.PhoneNumber == phoneNumber, cancellationToken);

        if (exists)
        {
            throw new ConflictException(AuthErrorCodes.UserAlreadyExists, "User already exists.");
        }

        Locker? locker = null;
        if (request.RegisteredLockerId.HasValue)
        {
            locker = await dbContext.Lockers.SingleOrDefaultAsync(
                candidate => candidate.Id == request.RegisteredLockerId.Value,
                cancellationToken) ?? throw new NotFoundException(LockerErrorCodes.NotFound, "Registered locker not found.");
            if (!await dbContext.OperationalLockers().AnyAsync(candidate => candidate.Id == locker.Id, cancellationToken))
            {
                throw new ConflictException(LockerErrorCodes.NotOperational, "Registered locker is not operational.");
            }
        }

        // Chỉ lấy mặc định của policy đang active khi tạo resident; không ghi đè lựa chọn của resident đã có.
        DeliveryApprovalMode defaultApprovalMode = await dbContext.SystemPolicies
            .Where(policy => policy.IsActive)
            .Select(policy => (DeliveryApprovalMode?)policy.DefaultApprovalMode)
            .SingleOrDefaultAsync(cancellationToken) ?? DeliveryApprovalMode.Auto;

        await using IDbContextTransaction? transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (locker is not null)
        {
            await LockerAvailability.LockScopeAsync(dbContext, locker.Id, cancellationToken);
            if (!await dbContext.OperationalLockers().AnyAsync(candidate => candidate.Id == locker.Id, cancellationToken))
                throw new ConflictException(LockerErrorCodes.NotOperational, "Registered locker is not operational.");
        }

        try
        {
            await otpService.VerifyAndConsumeEmailAsync(
                email!,
                request.OtpCode,
                OtpPurpose.Registration,
                null,
                cancellationToken);
        }
        catch (BadRequestException exception) when (exception.ErrorCode == AuthErrorCodes.InvalidOtp)
        {
            // No account changes have been staged yet. Persist the rejected attempt and
            // lockout instead of rolling them back with the unsuccessful registration.
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            throw;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        User user = new()
        {
            Id = Guid.NewGuid(),
            Email = email,
            PhoneNumber = phoneNumber,
            PasswordHash = passwordHashService.HashPassword(request.Password),
            Role = UserRole.Resident,
            Status = UserStatus.Active,
            MustChangePassword = false,
            CreatedAt = now,
            UpdatedAt = now,
            TermsVersion = request.TermsVersion!.Trim(),
            PrivacyVersion = request.PrivacyVersion!.Trim(),
            ConsentedAt = now
        };

        dbContext.Users.Add(user);
        dbContext.ResidentProfiles.Add(new ResidentProfile
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            RegisteredLockerId = locker?.Id,
            FullName = fullName,
            DeliveryApprovalMode = defaultApprovalMode,
            FaceRecognitionEnabled = false,
            CreatedAt = now,
            UpdatedAt = now
        });
        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            ActorUserId = user.Id,
            Action = "RegisterResident",
            EntityType = nameof(User),
            EntityId = user.Id,
            Result = AuditLogResult.Succeeded,
            IpAddress = ipAddress,
            OccurredAt = now
        });

        (AuthTokenResponse response, _) = IssueTokens(user, ipAddress, now);
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return response;
    }

    public async Task RequestRegistrationOtpAsync(
        RequestRegistrationOtpRequest request,
        CancellationToken cancellationToken)
    {
        string phoneNumber = NormalizePhone(request.PhoneNumber)
            ?? throw BadRequestException.For("phoneNumber", "Phone number is required.");
        if (!PhonePattern.IsMatch(phoneNumber))
        {
            throw BadRequestException.For("phoneNumber", "Phone number must contain 10 digits and start with 0.");
        }
        string? email = NormalizeEmail(request.Email);
        if (!IsValidEmail(email))
        {
            throw BadRequestException.For("email", "Email is required and must be valid.");
        }
        bool exists = await dbContext.Users.AnyAsync(user => user.PhoneNumber == phoneNumber, cancellationToken);
        if (exists)
        {
            return;
        }

        bool emailExists = await dbContext.Users.AnyAsync(user => user.Email == email, cancellationToken);
        if (emailExists)
        {
            return;
        }

        await otpService.IssueEmailAsync(email!, OtpPurpose.Registration, null, cancellationToken);
    }

    public async Task<AuthTokenResponse> LoginAsync(
        LoginRequest request,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        User? user = await FindUserByIdentifierAsync(request.LoginIdentifier, cancellationToken);
        await using var loginTransaction = user is not null && dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        if (loginTransaction is not null)
        {
            await dbContext.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"User\" WHERE \"Id\" = {user!.Id} FOR UPDATE", cancellationToken);
            await dbContext.Entry(user!).ReloadAsync(cancellationToken);
            string identifier = request.LoginIdentifier.Trim();
            if (user!.PhoneNumber != identifier && user.Email != NormalizeEmail(identifier)) user = null;
        }
        if (user is null || user.Status != UserStatus.Active ||
            !passwordHashService.VerifyPassword(request.Password, user.PasswordHash))
        {
            AddAuthAudit("Auth.LoginFailed", user?.Id, AuditLogResult.Failed, ipAddress);
            await dbContext.SaveChangesAsync(cancellationToken);
            if (loginTransaction is not null) await loginTransaction.CommitAsync(cancellationToken);
            throw new UnauthorizedException(AuthErrorCodes.InvalidCredentials, InvalidCredentialsMessage);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        user.LastLoginAt = now;
        user.UpdatedAt = now;

        (AuthTokenResponse response, _) = IssueTokens(user, ipAddress, now);
        AddAuthAudit("Auth.LoginSucceeded", user.Id, AuditLogResult.Succeeded, ipAddress);
        await dbContext.SaveChangesAsync(cancellationToken);
        if (loginTransaction is not null) await loginTransaction.CommitAsync(cancellationToken);

        return response;
    }

    public async Task<AuthTokenResponse> RefreshTokenAsync(
        RefreshTokenRequest request,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string tokenHash = tokenHashService.HashToken(request.RefreshToken);
        RefreshToken? token = await dbContext.RefreshTokens
            .Include(refreshToken => refreshToken.User)
            .SingleOrDefaultAsync(refreshToken =>
                refreshToken.TokenHash == tokenHash &&
                refreshToken.RevokedAt == null &&
                refreshToken.ExpiresAt > now, cancellationToken);

        await using var refreshTransaction = token is not null && dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        if (refreshTransaction is not null)
        {
            await dbContext.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"User\" WHERE \"Id\" = {token!.UserId} FOR UPDATE", cancellationToken);
            await dbContext.Entry(token!).ReloadAsync(cancellationToken);
            await dbContext.Entry(token!.User).ReloadAsync(cancellationToken);
        }
        if (token is null || token.User.Status != UserStatus.Active || token.RevokedAt is not null || token.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            AddAuthAudit("Auth.InvalidRefreshToken", token?.UserId, AuditLogResult.Failed, ipAddress);
            await dbContext.SaveChangesAsync(cancellationToken);
            if (refreshTransaction is not null) await refreshTransaction.CommitAsync(cancellationToken);
            throw new UnauthorizedException(AuthErrorCodes.InvalidRefreshToken, "Invalid refresh token.");
        }

        (AuthTokenResponse response, RefreshToken replacementToken) = IssueTokens(token.User, ipAddress, now);
        token.RevokedAt = now;
        token.RevokedByIp = ipAddress;
        token.ReplacedByTokenId = replacementToken.Id;

        await dbContext.SaveChangesAsync(cancellationToken);
        if (refreshTransaction is not null) await refreshTransaction.CommitAsync(cancellationToken);

        return response;
    }

    public async Task LogoutAsync(
        RefreshTokenRequest request,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        string tokenHash = tokenHashService.HashToken(request.RefreshToken);
        RefreshToken? token = await dbContext.RefreshTokens.SingleOrDefaultAsync(refreshToken =>
            refreshToken.TokenHash == tokenHash &&
            refreshToken.RevokedAt == null, cancellationToken);

        if (token is null)
        {
            return;
        }

        token.RevokedAt = DateTimeOffset.UtcNow;
        token.RevokedByIp = ipAddress;

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<UserProfileResponse> GetCurrentUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        User user = await dbContext.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == userId, cancellationToken)
            ?? throw new NotFoundException(UserErrorCodes.NotFound, "User not found.");

        return ToProfile(user);
    }

    public async Task RequestPasswordResetAsync(
        RequestPasswordResetRequest request,
        CancellationToken cancellationToken)
    {
        User? user = await FindUserByIdentifierAsync(request.LoginIdentifier, cancellationToken);
        if (user is not null && UsesEmailPasswordReset(user, request.LoginIdentifier))
            await otpService.IssueEmailAsync(user.Email!, OtpPurpose.PasswordReset, user.Id, cancellationToken);
        else if (user?.PhoneNumber is not null)
            await otpService.IssueAsync(user.PhoneNumber, OtpPurpose.PasswordReset, user.Id, cancellationToken);
    }

    public async Task ResetPasswordAsync(
        ResetPasswordRequest request,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        User user = await FindUserByIdentifierAsync(request.LoginIdentifier, cancellationToken)
            ?? throw new BadRequestException(AuthErrorCodes.InvalidOtp, "Invalid OTP.");

        if (user.PhoneNumber is null && (user.Email is null || user.Role == UserRole.Resident))
        {
            throw new BadRequestException(AuthErrorCodes.InvalidOtp, "Invalid OTP.");
        }

        if (string.IsNullOrWhiteSpace(request.NewPassword) || request.NewPassword.Length < 8)
        {
            throw BadRequestException.For("newPassword", "Password must contain at least 8 characters.");
        }

        if (UsesEmailPasswordReset(user, request.LoginIdentifier))
            await otpService.VerifyAndConsumeEmailAsync(user.Email!, request.OtpCode,
                OtpPurpose.PasswordReset, user.Id, cancellationToken);
        else
            await otpService.VerifyAndConsumeAsync(user.PhoneNumber!, request.OtpCode,
                OtpPurpose.PasswordReset, user.Id, cancellationToken);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        user.PasswordHash = passwordHashService.HashPassword(request.NewPassword);
        user.MustChangePassword = false;
        user.UpdatedAt = now;
        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            ActorUserId = user.Id,
            Action = "ResetPassword",
            EntityType = nameof(User),
            EntityId = user.Id,
            Result = AuditLogResult.Succeeded,
            IpAddress = ipAddress,
            OccurredAt = now
        });

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    // Internal web accounts choose email by entering email, even when a phone is also stored.
    // Keep the existing resident and explicit phone-identifier reset contracts unchanged.
    private static bool UsesEmailPasswordReset(User user, string identifier) =>
        user.Role is UserRole.Administrator or UserRole.LockerOperator &&
        user.Email is not null && user.Email == NormalizeEmail(identifier);

    private (AuthTokenResponse Response, RefreshToken RefreshToken) IssueTokens(User user, string? ipAddress, DateTimeOffset now)
    {
        (string accessToken, DateTimeOffset accessTokenExpiresAt) = jwtTokenService.CreateAccessToken(user);
        string refreshToken = tokenHashService.CreateSecureToken();
        RefreshToken storedRefreshToken = new()
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = tokenHashService.HashToken(refreshToken),
            ExpiresAt = now.AddDays(GetRefreshTokenDays()),
            CreatedAt = now,
            CreatedByIp = ipAddress
        };

        dbContext.RefreshTokens.Add(storedRefreshToken);

        AuthTokenResponse response = new(
            accessToken,
            refreshToken,
            accessTokenExpiresAt,
            storedRefreshToken.ExpiresAt,
            ToProfile(user));

        return (response, storedRefreshToken);
    }

    private async Task<User?> FindUserByIdentifierAsync(string identifier, CancellationToken cancellationToken)
    {
        string normalized = identifier.Trim();
        string normalizedEmail = NormalizeEmail(normalized) ?? normalized;

        return await dbContext.Users.SingleOrDefaultAsync(user =>
            user.Email == normalizedEmail ||
            user.PhoneNumber == normalized, cancellationToken);
    }

    private int GetRefreshTokenDays() =>
        int.TryParse(configuration["Jwt:RefreshTokenDays"], out int days) ? days : 30;

    private void AddAuthAudit(string action, Guid? actorUserId, AuditLogResult result, string? ipAddress) =>
        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            ActorUserId = actorUserId,
            Action = action,
            EntityType = nameof(User),
            EntityId = actorUserId,
            Result = result,
            IpAddress = ipAddress,
            OccurredAt = DateTimeOffset.UtcNow
        });

    private static UserProfileResponse ToProfile(User user) => new(
        user.Id,
        user.PhoneNumber,
        user.Email,
        user.Role.ToString(),
        user.Status.ToString(),
        user.MustChangePassword,
        user.LastLoginAt);

    private static string? NormalizeEmail(string? email) =>
        string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();

    private static bool IsValidEmail(string? email) =>
        email is not null && email.Length <= 254 && MailAddress.TryCreate(email, out MailAddress? address) &&
        string.Equals(address.Address, email, StringComparison.Ordinal) && address.Host.Contains('.');

    private static string? NormalizePhone(string? phoneNumber) =>
        string.IsNullOrWhiteSpace(phoneNumber) ? null : phoneNumber.Trim();

    private static void ValidateConsent(RegisterRequest request)
    {
        if (!string.Equals(request.TermsVersion?.Trim(), CurrentTermsVersion, StringComparison.Ordinal))
            throw BadRequestException.For("termsVersion", "Terms version is required and must be current.");
        if (!string.Equals(request.PrivacyVersion?.Trim(), CurrentPrivacyVersion, StringComparison.Ordinal))
            throw BadRequestException.For("privacyVersion", "Privacy version is required and must be current.");
        if (request.ConsentedAt is null || request.ConsentedAt.Value > DateTimeOffset.UtcNow.AddMinutes(5))
            throw BadRequestException.For("consentedAt", "Consent timestamp is required and must be valid.");
    }
    public async Task<AuthTokenResponse> ChangePasswordAsync(
        Guid userId,
        ChangePasswordRequest request,
        string? ipAddress,
        CancellationToken cancellationToken)
    {
        User user = await dbContext.Users
            .Include(candidate => candidate.RefreshTokens)
            .SingleOrDefaultAsync(candidate => candidate.Id == userId, cancellationToken)
            ?? throw new NotFoundException(UserErrorCodes.NotFound, "User not found.");

        if (!passwordHashService.VerifyPassword(request.CurrentPassword, user.PasswordHash))
            throw new BadRequestException(AuthErrorCodes.InvalidPassword, "Current password is incorrect.");
        if (string.IsNullOrWhiteSpace(request.NewPassword) || request.NewPassword.Length < 8)
            throw BadRequestException.For("newPassword", "Password must contain at least 8 characters.");
        if (passwordHashService.VerifyPassword(request.NewPassword, user.PasswordHash))
            throw new BadRequestException(AuthErrorCodes.InvalidPassword, "New password must be different from the current password.");

        DateTimeOffset now = DateTimeOffset.UtcNow;
        user.PasswordHash = passwordHashService.HashPassword(request.NewPassword);
        user.MustChangePassword = false;
        user.UpdatedAt = now;
        foreach (RefreshToken token in user.RefreshTokens.Where(token => token.RevokedAt == null))
        {
            token.RevokedAt = now;
            token.RevokedByIp = ipAddress;
        }

        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            ActorUserId = user.Id,
            Action = "Auth.PasswordChanged",
            EntityType = nameof(User),
            EntityId = user.Id,
            Result = AuditLogResult.Succeeded,
            IpAddress = ipAddress,
            OccurredAt = now
        });
        (AuthTokenResponse response, _) = IssueTokens(user, ipAddress, now);
        await dbContext.SaveChangesAsync(cancellationToken);
        return response;
    }


}
