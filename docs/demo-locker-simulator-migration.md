# Demo Locker Door Simulator — Migration & Seed Data

Tài liệu này mô tả migration seed dữ liệu và API mô phỏng phục vụ thuyết trình cho nhánh `demo/locker-door-simulator`.

## 1. Migration liên quan

- **Migration ID:** `20261209151547_SeedDemoLockerSimulatorData`
- **File:** `smart-locking-be.Infrastructure/Persistence/Migrations/20261209151547_SeedDemoLockerSimulatorData.cs`
- **Tính chất:** Pure SQL data migration (chỉ `INSERT ... ON CONFLICT` trong `Up` và `DELETE` đúng các ID seed trong `Down`), không thay đổi schema database.
- **Idempotency:** An toàn khi chạy trên database đã có dữ liệu; các bản ghi `Locker` và `LockerCompartment` demo sẽ được cập nhật về `ConnectionStatus = 'Online'` và `DoorStatus = 'Closed'`.

## 2. Dữ liệu được seed trong PostgreSQL

### 2.1. Tủ Locker (`"Locker"`)

| Id | Code | DeviceIdentifier | Số ngăn | OperationalStatus | ConnectionStatus | Địa chỉ |
| :--- | :--- | :--- | :---: | :--- | :--- | :--- |
| `d0000000-0000-0000-0000-000000000001` | `DEMO-A` | `DEMO-309228` | 4 | `Operational` | `Online` | Sảnh chính Tòa FPT Plaza 1 · Khu đô thị FPT City (Demo 4 ngăn) |
| `d0000000-0000-0000-0000-000000000002` | `DEMO-B` | `DEMO-1A0844` | 1 | `Operational` | `Online` | Sảnh phụ Tòa FPT Plaza 2 · Khu đô thị FPT City (Demo 1 ngăn) |

### 2.2. Ngăn tủ (`"LockerCompartment"`)

| Id | Locker (`Code`) | Code | HardwareCode | HardwareChannel | OperationalStatus | DoorStatus |
| :--- | :--- | :--- | :--- | :---: | :--- | :--- |
| `d1000000-0000-0000-0000-000000000001` | `DEMO-A` | `A01` | `DEMO-CH-01` | 1 | `Operational` | `Closed` |
| `d1000000-0000-0000-0000-000000000002` | `DEMO-A` | `A02` | `DEMO-CH-02` | 2 | `Operational` | `Closed` |
| `d1000000-0000-0000-0000-000000000003` | `DEMO-A` | `A03` | `DEMO-CH-03` | 3 | `Operational` | `Closed` |
| `d1000000-0000-0000-0000-000000000004` | `DEMO-A` | `A04` | `DEMO-CH-04` | 4 | `Operational` | `Closed` |
| `d1000000-0000-0000-0000-000000000005` | `DEMO-B` | `B01` | `DEMO-CH-01` | 1 | `Operational` | `Closed` |

### 2.3. Cư dân mẫu (`"User"` & `"ResidentProfile"`)

| User Id | ResidentProfile Id | Họ tên | Email | SĐT | Tủ đăng ký | ApprovalMode |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `d2000000-0000-0000-0000-000000000001` | `d3000000-0000-0000-0000-000000000001` | Nguyễn Minh Khôi | `demo.khoi@boxora.local` | `0909888001` | `DEMO-A` | `Auto` |
| `d2000000-0000-0000-0000-000000000002` | `d3000000-0000-0000-0000-000000000002` | Trần Thảo Vy | `demo.vy@boxora.local` | `0909888002` | `DEMO-A` | `Auto` |

> Lưu ý: `PasswordHash` của 2 user mẫu là `'DEMO_SEED_HASH'` (chỉ dùng để hiển thị thông tin người nhận kiện hàng trên simulator, không dùng để đăng nhập).

### 2.4. Yêu cầu giao hàng & Kiện hàng mẫu (`"DeliveryRequest"` & `"Parcel"`)

Phần này chỉ được insert nếu bảng `"SystemPolicy"` đã có ít nhất 1 bản ghi (ưu tiên bản ghi `IsActive = true`, mới nhất):

| DeliveryRequest Id | Parcel Id | ParcelCode | Ngăn tủ | Người nhận | Status (`Parcel`) |
| :--- | :--- | :--- | :---: | :--- | :--- |
| `d4000000-0000-0000-0000-000000000001` | `d5000000-0000-0000-0000-000000000001` | `BOX-DEMO-0842` | `A02` | Nguyễn Minh Khôi (`0909888001`) | `Stored` |
| `d4000000-0000-0000-0000-000000000002` | `d5000000-0000-0000-0000-000000000002` | `BOX-DEMO-0851` | `A03` | Trần Thảo Vy (`0909888002`) | `Stored` |

### 2.5. Nhật ký sự kiện khởi tạo (`"LockerEvent"`)

- `d6000000-0000-0000-0000-000000000001`: `ConnectionChanged` (`Offline` → `Online`) cho tủ `DEMO-A`.
- `d6000000-0000-0000-0000-000000000002`: `DoorChanged` (`Unknown` → `Closed`) cho ngăn `A01`.
- `d6000000-0000-0000-0000-000000000003`: `ConnectionChanged` (`Offline` → `Online`) cho tủ `DEMO-B`.

## 3. Cách áp dụng & Rollback Migration

### Áp dụng migration lên PostgreSQL local

```bash
dotnet ef database update \
  --project smart-locking-be.Infrastructure \
  --startup-project smart-locking-be.API
```

> **Lưu ý nếu DB hoàn toàn trống:** Migration này kiểm tra `SELECT "Id" FROM "SystemPolicy" ... LIMIT 1`. Nếu DB chưa có `SystemPolicy` tại thời điểm chạy migration, 2 kiện hàng mẫu `BOX-DEMO-0842` và `BOX-DEMO-0851` sẽ không được tạo (các tủ, ngăn tủ, user và event vẫn được tạo bình thường). Có thể seed `SystemPolicy` trước (bằng `LocalDevSeeder` khi chạy API ở môi trường `Development`, hoặc tool `SmartLocking.DemoSeeder`), rồi chạy lại migration hoặc rollback/re-apply.

### Rollback migration

Quay về migration ngay trước đó (`20261206041137_AddFixedCompartmentsAndReturnRecipient`):

```bash
dotnet ef database update 20261206041137_AddFixedCompartmentsAndReturnRecipient \
  --project smart-locking-be.Infrastructure \
  --startup-project smart-locking-be.API
```

## 4. API Simulator đi kèm (chỉ môi trường Development)

- **Controller:** `smart-locking-be.API/Controllers/DemoLockerSimulatorController.cs`
- **Base route:** `/api/demo/locker-simulator` (trả về HTTP `404` ngoài môi trường `Development`)
- **Reset dữ liệu demo:** `POST /api/demo/locker-simulator/lockers/{lockerId}/reset` đưa tủ về `Online`, đóng tất cả cửa về `Closed`, khôi phục `BOX-DEMO-0842` và `BOX-DEMO-0851` về `Stored`, và đánh dấu `Removed` các kiện `BOX-DEMO-*` phát sinh thêm trong lúc demo.
