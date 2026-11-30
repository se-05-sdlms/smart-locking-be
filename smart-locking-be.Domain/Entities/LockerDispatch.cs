using smart_locking_be.Domain.Enums;

namespace smart_locking_be.Domain.Entities;

/// <summary>
/// Chuyến điều phối nhân viên vận hành đến xử lý một hoặc nhiều sự cố tại cùng một tủ locker.
/// </summary>
public sealed class LockerDispatch
{
    public Guid Id { get; set; }
    public Guid LockerId { get; set; }
    public Guid? OperatorUserId { get; set; }
    public Guid? AssignedByUserId { get; set; }
    public DateTimeOffset? AssignedAt { get; set; }
    public int Version { get; set; } = 1;
    public LockerDispatchStatus Status { get; set; }
    public int? EstimatedMinutes { get; set; }
    public DateTimeOffset? EstimatedArrivalAt { get; set; }
    public DateTimeOffset? DepartedAt { get; set; }
    public DateTimeOffset? ArrivedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Locker Locker { get; set; } = null!;
    public User? OperatorUser { get; set; }
    public User? AssignedByUser { get; set; }
    public ICollection<Incident> Incidents { get; set; } = new List<Incident>();
}
