using smart_locking_be.Application.DTOs.Common;
using smart_locking_be.Application.DTOs.Returns;

namespace smart_locking_be.Application.Interfaces.Services;

public interface IReturnRequestService
{
    Task<ReturnRequestResponse> CreateAsync(Guid residentUserId, CreateReturnRequest request, CancellationToken cancellationToken = default);
    Task<PagedResult<ReturnRequestResponse>> GetMineAsync(
        Guid residentUserId,
        CancellationToken cancellationToken = default,
        int pageNumber = 1,
        int pageSize = 20);
    Task<ReturnRequestResponse> GetAsync(Guid residentUserId, Guid id, CancellationToken cancellationToken = default);
    Task<ResolveReturnRecipientResponse> ResolveRecipientAsync(string phone, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IncomingReturnResponse>> GetIncomingAsync(Guid recipientUserId, string? lockerCode = null, CancellationToken cancellationToken = default);
    Task<ReturnUnlockResponse> OpenCompartmentAsync(Guid residentUserId, Guid id, string? scannedLockerCode = null, CancellationToken cancellationToken = default);
    Task<ReturnUnlockResponse> RecipientOpenCompartmentAsync(Guid recipientUserId, Guid id, string scannedLockerCode, CancellationToken cancellationToken = default);
    Task<ReturnRequestResponse> CancelAsync(Guid residentUserId, Guid id, CancellationToken cancellationToken = default);
    Task FinalizeDepositAsync(
        Guid id,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken = default,
        ICollection<Func<CancellationToken, Task>>? postCommitActions = null);
    Task<int> ExpireReservationsAsync(CancellationToken cancellationToken = default);
}
