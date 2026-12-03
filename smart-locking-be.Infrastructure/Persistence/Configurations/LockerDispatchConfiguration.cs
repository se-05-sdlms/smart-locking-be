using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using smart_locking_be.Domain.Entities;

namespace smart_locking_be.Infrastructure.Persistence.Configurations;

public sealed class LockerDispatchConfiguration() : BaseConfiguration<LockerDispatch>(entity => entity.Id)
{
    protected override void ConfigureEntity(EntityTypeBuilder<LockerDispatch> builder)
    {
        EnumAsString(builder.Property(entity => entity.Status)).IsRequired();
        builder.Property(entity => entity.Version).IsRequired().HasDefaultValue(1);
        Varchar(builder.Property(entity => entity.Notes)).HasMaxLength(2000);

        builder.HasOne(entity => entity.Locker)
            .WithMany(locker => locker.Dispatches)
            .HasForeignKey(entity => entity.LockerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(entity => entity.OperatorUser)
            .WithMany(user => user.LockerDispatches)
            .HasForeignKey(entity => entity.OperatorUserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(entity => entity.AssignedByUser)
            .WithMany()
            .HasForeignKey(entity => entity.AssignedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(entity => entity.LockerId)
            .IsUnique()
            .HasFilter("\"Status\" IN ('Queued', 'EnRoute', 'OnSite')")
            .HasDatabaseName("UX_LockerDispatch_LockerId_Active");
        builder.HasIndex(entity => new { entity.LockerId, entity.Status })
            .HasDatabaseName("IX_LockerDispatch_LockerId_Status");
        builder.HasIndex(entity => entity.AssignedByUserId)
            .HasDatabaseName("IX_LockerDispatch_AssignedByUserId");
        builder.HasIndex(entity => new { entity.OperatorUserId, entity.Status })
            .HasDatabaseName("IX_LockerDispatch_OperatorUserId_Status");
    }
}
