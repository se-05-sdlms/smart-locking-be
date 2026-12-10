using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace smart_locking_be.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SeedDemoLockerSimulatorData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DO $$
DECLARE
    v_policy_id uuid;
    v_now timestamptz := NOW();
BEGIN
    -- 1. Lockers demo dự phòng thuyết trình (Tủ A 4 ngăn + Tủ B 1 ngăn)
    INSERT INTO ""Locker"" (
        ""Id"", ""Code"", ""Address"", ""RecoveryAddress"", ""DeviceIdentifier"",
        ""OperationalStatus"", ""ConnectionStatus"", ""LastSeenAt"", ""CreatedAt"", ""UpdatedAt""
    )
    VALUES
        (
            'd0000000-0000-0000-0000-000000000001',
            'DEMO-A',
            'Sảnh chính Tòa FPT Plaza 1 · Khu đô thị FPT City (Demo 4 ngăn)',
            'Quầy Lễ tân Sảnh A · FPT Plaza 1',
            'DEMO-309228',
            'Operational',
            'Online',
            v_now,
            v_now,
            v_now
        ),
        (
            'd0000000-0000-0000-0000-000000000002',
            'DEMO-B',
            'Sảnh phụ Tòa FPT Plaza 2 · Khu đô thị FPT City (Demo 1 ngăn)',
            'Quầy Lễ tân Sảnh B · FPT Plaza 2',
            'DEMO-1A0844',
            'Operational',
            'Online',
            v_now,
            v_now,
            v_now
        )
    ON CONFLICT (""Id"") DO UPDATE
        SET ""ConnectionStatus"" = 'Online',
            ""LastSeenAt"" = v_now,
            ""UpdatedAt"" = v_now;

    -- 2. Các ngăn tủ demo khớp đúng kênh phần cứng (CH1..CH4 cho Tủ A, CH1 cho Tủ B)
    INSERT INTO ""LockerCompartment"" (
        ""Id"", ""LockerId"", ""Code"", ""HardwareCode"", ""HardwareChannel"",
        ""OperationalStatus"", ""DoorStatus"", ""DoorStatusObservedAt"", ""CreatedAt"", ""UpdatedAt""
    )
    VALUES
        ('d1000000-0000-0000-0000-000000000001', 'd0000000-0000-0000-0000-000000000001', 'A01', 'DEMO-CH-01', 1, 'Operational', 'Closed', v_now, v_now, v_now),
        ('d1000000-0000-0000-0000-000000000002', 'd0000000-0000-0000-0000-000000000001', 'A02', 'DEMO-CH-02', 2, 'Operational', 'Closed', v_now, v_now, v_now),
        ('d1000000-0000-0000-0000-000000000003', 'd0000000-0000-0000-0000-000000000001', 'A03', 'DEMO-CH-03', 3, 'Operational', 'Closed', v_now, v_now, v_now),
        ('d1000000-0000-0000-0000-000000000004', 'd0000000-0000-0000-0000-000000000001', 'A04', 'DEMO-CH-04', 4, 'Operational', 'Closed', v_now, v_now, v_now),
        ('d1000000-0000-0000-0000-000000000005', 'd0000000-0000-0000-0000-000000000002', 'B01', 'DEMO-CH-01', 1, 'Operational', 'Closed', v_now, v_now, v_now)
    ON CONFLICT (""Id"") DO UPDATE
        SET ""DoorStatus"" = 'Closed',
            ""DoorStatusObservedAt"" = v_now,
            ""UpdatedAt"" = v_now;

    -- 3. Cư dân demo để hiển thị kiện hàng đang lưu trong ngăn A02 & A03
    INSERT INTO ""User"" (
        ""Id"", ""Email"", ""PhoneNumber"", ""PasswordHash"", ""Role"", ""Status"", ""MustChangePassword"", ""CreatedAt"", ""UpdatedAt""
    )
    VALUES
        ('d2000000-0000-0000-0000-000000000001', 'demo.khoi@boxora.local', '0909888001', 'DEMO_SEED_HASH', 'Resident', 'Active', FALSE, v_now, v_now),
        ('d2000000-0000-0000-0000-000000000002', 'demo.vy@boxora.local',   '0909888002', 'DEMO_SEED_HASH', 'Resident', 'Active', FALSE, v_now, v_now)
    ON CONFLICT (""Id"") DO NOTHING;

    INSERT INTO ""ResidentProfile"" (
        ""Id"", ""UserId"", ""RegisteredLockerId"", ""FullName"", ""DeliveryApprovalMode"", ""FaceRecognitionEnabled"", ""CreatedAt"", ""UpdatedAt""
    )
    VALUES
        ('d3000000-0000-0000-0000-000000000001', 'd2000000-0000-0000-0000-000000000001', 'd0000000-0000-0000-0000-000000000001', 'Nguyễn Minh Khôi', 'Auto', FALSE, v_now, v_now),
        ('d3000000-0000-0000-0000-000000000002', 'd2000000-0000-0000-0000-000000000002', 'd0000000-0000-0000-0000-000000000001', 'Trần Thảo Vy',     'Auto', FALSE, v_now, v_now)
    ON CONFLICT (""Id"") DO NOTHING;

    -- 4. Tạo DeliveryRequest + Parcel mẫu cho ngăn A02 và A03 nếu đã có SystemPolicy
    SELECT ""Id"" INTO v_policy_id
    FROM ""SystemPolicy""
    ORDER BY ""IsActive"" DESC, ""CreatedAt"" DESC
    LIMIT 1;

    IF v_policy_id IS NOT NULL THEN
        INSERT INTO ""DeliveryRequest"" (
            ""Id"", ""ResidentProfileId"", ""LockerId"", ""SystemPolicyId"", ""AllocatedCompartmentId"",
            ""GuestSessionTokenHash"", ""RecipientPhoneSnapshot"", ""ApprovalModeSnapshot"", ""Status"",
            ""LastActivityAt"", ""SessionExpiresAt"", ""AllocatedAt"", ""CreatedAt"", ""UpdatedAt""
        )
        VALUES
            (
                'd4000000-0000-0000-0000-000000000001',
                'd3000000-0000-0000-0000-000000000001',
                'd0000000-0000-0000-0000-000000000001',
                v_policy_id,
                'd1000000-0000-0000-0000-000000000002',
                'demo_session_hash_a02',
                '0909888001',
                'Auto',
                'Deposited',
                v_now - INTERVAL '20 minutes',
                v_now + INTERVAL '10 minutes',
                v_now - INTERVAL '21 minutes',
                v_now - INTERVAL '22 minutes',
                v_now - INTERVAL '20 minutes'
            ),
            (
                'd4000000-0000-0000-0000-000000000002',
                'd3000000-0000-0000-0000-000000000002',
                'd0000000-0000-0000-0000-000000000001',
                v_policy_id,
                'd1000000-0000-0000-0000-000000000003',
                'demo_session_hash_a03',
                '0909888002',
                'Auto',
                'Deposited',
                v_now - INTERVAL '12 minutes',
                v_now + INTERVAL '18 minutes',
                v_now - INTERVAL '13 minutes',
                v_now - INTERVAL '14 minutes',
                v_now - INTERVAL '12 minutes'
            )
        ON CONFLICT (""Id"") DO NOTHING;

        INSERT INTO ""Parcel"" (
            ""Id"", ""DeliveryRequestId"", ""ParcelCode"", ""Status"",
            ""StoredAt"", ""PickupDueAt"", ""MaxStorageUntil"", ""CreatedAt"", ""UpdatedAt""
        )
        VALUES
            (
                'd5000000-0000-0000-0000-000000000001',
                'd4000000-0000-0000-0000-000000000001',
                'BOX-DEMO-0842',
                'Stored',
                v_now - INTERVAL '20 minutes',
                v_now + INTERVAL '24 hours',
                v_now + INTERVAL '48 hours',
                v_now - INTERVAL '20 minutes',
                v_now - INTERVAL '20 minutes'
            ),
            (
                'd5000000-0000-0000-0000-000000000002',
                'd4000000-0000-0000-0000-000000000002',
                'BOX-DEMO-0851',
                'Stored',
                v_now - INTERVAL '12 minutes',
                v_now + INTERVAL '24 hours',
                v_now + INTERVAL '48 hours',
                v_now - INTERVAL '12 minutes',
                v_now - INTERVAL '12 minutes'
            )
        ON CONFLICT (""Id"") DO NOTHING;
    END IF;

    -- 5. Nhật ký sự kiện khởi tạo trong LockerEvent
    INSERT INTO ""LockerEvent"" (
        ""Id"", ""LockerId"", ""LockerCompartmentId"", ""EventType"", ""PreviousValue"", ""NewValue"",
        ""Severity"", ""Reason"", ""Details"", ""OccurredAt"", ""ReceivedAt""
    )
    VALUES
        (
            'd6000000-0000-0000-0000-000000000001',
            'd0000000-0000-0000-0000-000000000001',
            NULL,
            'ConnectionChanged',
            'Offline',
            'Online',
            'Info',
            'Migration seed khởi tạo tủ DEMO-A trực tuyến',
            'lockers/DEMO-309228/status -> online (LWT configured)',
            v_now - INTERVAL '2 minutes',
            v_now - INTERVAL '2 minutes'
        ),
        (
            'd6000000-0000-0000-0000-000000000002',
            'd0000000-0000-0000-0000-000000000001',
            'd1000000-0000-0000-0000-000000000001',
            'DoorChanged',
            'Unknown',
            'Closed',
            'Info',
            'Đồng bộ công tắc hành trình khởi tạo',
            'lockers/DEMO-309228/doors/1/status -> CLOSED (debounce 50ms)',
            v_now - INTERVAL '1 minute',
            v_now - INTERVAL '1 minute'
        ),
        (
            'd6000000-0000-0000-0000-000000000003',
            'd0000000-0000-0000-0000-000000000002',
            NULL,
            'ConnectionChanged',
            'Offline',
            'Online',
            'Info',
            'Migration seed khởi tạo tủ DEMO-B trực tuyến',
            'lockers/DEMO-1A0844/status -> online (LWT configured)',
            v_now - INTERVAL '2 minutes',
            v_now - INTERVAL '2 minutes'
        )
    ON CONFLICT (""Id"") DO NOTHING;
END $$;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DELETE FROM ""LockerEvent"" WHERE ""LockerId"" IN ('d0000000-0000-0000-0000-000000000001', 'd0000000-0000-0000-0000-000000000002');
DELETE FROM ""Parcel"" WHERE ""Id"" IN ('d5000000-0000-0000-0000-000000000001', 'd5000000-0000-0000-0000-000000000002');
DELETE FROM ""DeliveryRequest"" WHERE ""Id"" IN ('d4000000-0000-0000-0000-000000000001', 'd4000000-0000-0000-0000-000000000002');
DELETE FROM ""LockerCompartment"" WHERE ""LockerId"" IN ('d0000000-0000-0000-0000-000000000001', 'd0000000-0000-0000-0000-000000000002');
DELETE FROM ""ResidentProfile"" WHERE ""Id"" IN ('d3000000-0000-0000-0000-000000000001', 'd3000000-0000-0000-0000-000000000002');
DELETE FROM ""User"" WHERE ""Id"" IN ('d2000000-0000-0000-0000-000000000001', 'd2000000-0000-0000-0000-000000000002');
DELETE FROM ""Locker"" WHERE ""Id"" IN ('d0000000-0000-0000-0000-000000000001', 'd0000000-0000-0000-0000-000000000002');
");
        }
    }
}
