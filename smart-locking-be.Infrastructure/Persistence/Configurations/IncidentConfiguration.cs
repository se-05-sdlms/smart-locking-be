using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using smart_locking_be.Domain.Entities;

namespace smart_locking_be.Infrastructure.Persistence.Configurations;

public sealed class IncidentConfiguration() : BaseConfiguration<Incident>(entity => entity.Id)
{
    protected override void ConfigureEntity(EntityTypeBuilder<Incident> builder)
    {
        Varchar(builder.Property(entity => entity.ReporterName)).HasMaxLength(150);
        Varchar(builder.Property(entity => entity.ReporterPhone)).HasMaxLength(20);
        Varchar(builder.Property(entity => entity.ReferenceCode)).IsRequired().HasMaxLength(20).HasDefaultValue(string.Empty);
        Varchar(builder.Property(entity => entity.GuestLookupTokenHash)).HasMaxLength(128);
        Varchar(builder.Property(entity => entity.Category)).HasMaxLength(100);
        Varchar(builder.Property(entity => entity.Type)).IsRequired().HasMaxLength(100);
        EnumAsString(builder.Property(entity => entity.Source)).IsRequired();
        EnumAsString(builder.Property(entity => entity.Status)).IsRequired();
        EnumAsString(builder.Property(entity => entity.HandlingMode)).IsRequired();
        EnumAsString(builder.Property(entity => entity.WorkflowStage)).IsRequired();
        builder.Property(entity => entity.RequiresSiteVisit).IsRequired().HasDefaultValue(false);
        Varchar(builder.Property(entity => entity.Title)).IsRequired().HasMaxLength(200);
        Text(builder.Property(entity => entity.Description)).IsRequired();
        Varchar(builder.Property(entity => entity.EvidenceUrl)).HasMaxLength(2048);
        Text(builder.Property(entity => entity.ResolutionSummary));

        builder.HasOne(entity => entity.ReporterUser)
            .WithMany(user => user.ReportedIncidents)
            .HasForeignKey(entity => entity.ReporterUserId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(entity => entity.DeliveryRequest)
            .WithMany(request => request.Incidents)
            .HasForeignKey(entity => entity.DeliveryRequestId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(entity => entity.Parcel)
            .WithMany(parcel => parcel.Incidents)
            .HasForeignKey(entity => entity.ParcelId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(entity => entity.Locker)
            .WithMany(locker => locker.Incidents)
            .HasForeignKey(entity => entity.LockerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(entity => entity.LockerCompartment)
            .WithMany(compartment => compartment.Incidents)
            .HasForeignKey(entity => entity.LockerCompartmentId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(entity => entity.PaymentTransaction)
            .WithMany(payment => payment.Incidents)
            .HasForeignKey(entity => entity.PaymentTransactionId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(entity => entity.ReturnRequest)
            .WithMany(request => request.Incidents)
            .HasForeignKey(entity => entity.ReturnRequestId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(entity => entity.AssignedOperatorUser)
            .WithMany(user => user.AssignedIncidents)
            .HasForeignKey(entity => entity.AssignedOperatorUserId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(entity => entity.LockerDispatch)
            .WithMany(dispatch => dispatch.Incidents)
            .HasForeignKey(entity => entity.LockerDispatchId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(entity => new { entity.Status, entity.AssignedOperatorUserId })
            .HasDatabaseName("IX_Incident_Status_AssignedOperator");
        builder.HasIndex(entity => entity.ReferenceCode)
            .HasDatabaseName("IX_Incident_ReferenceCode");
        builder.HasIndex(entity => entity.GuestLookupTokenHash)
            .HasDatabaseName("IX_Incident_GuestLookupTokenHash");
        builder.HasIndex(entity => entity.LockerDispatchId)
            .HasDatabaseName("IX_Incident_LockerDispatchId");
        builder.HasIndex(entity => entity.ParcelId)
            .HasDatabaseName("IX_Incident_ParcelId");
        builder.HasIndex(entity => entity.ReturnRequestId)
            .HasDatabaseName("IX_Incident_ReturnRequestId");
        builder.HasIndex(entity => new { entity.LockerId, entity.Status })
            .HasDatabaseName("IX_Incident_LockerId_Status");
        builder.HasIndex(entity => entity.CreatedAt)
            .HasDatabaseName("IX_Incident_CreatedAt");

        builder.ToTable("Incident", table => table.HasCheckConstraint(
            "CK_Incident_ResolvedAt",
            "\"Status\" <> 'Resolved' OR \"ResolvedAt\" IS NOT NULL"));
    }
}
