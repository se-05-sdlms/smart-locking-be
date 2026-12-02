using Microsoft.EntityFrameworkCore;
using smart_locking_be.Infrastructure.Persistence;

namespace smart_locking_be.Infrastructure.Services;

internal static class EmergencyUnlockLock
{
    // Serialize overlapping emergency unlocks for the same compartment across the full transaction
    // without taking a row lock on "LockerCompartment", avoiding AB/BA deadlocks with
    // Locker -> LockerCompartment mutations (such as MQTT door signals) when linked-incident updates lock Locker.
    public static async Task TryAcquireCommandSlotAsync(
        ApplicationDbContext db, Guid compartmentId, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return;
        byte[] bytes = compartmentId.ToByteArray();
        long lockKey = BitConverter.ToInt64(bytes, 0) ^ BitConverter.ToInt64(bytes, 8);
        bool acquired = await db.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({lockKey}) AS \"Value\"")
            .SingleAsync(ct);
        if (!acquired)
        {
            throw new ConflictException(LockerErrorCodes.UnlockInProgress, "An unlock command for this compartment is already in progress.");
        }
    }
}
