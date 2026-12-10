# Demo Locker Door Simulator — Cài Database, Migration & Seed Data

Tài liệu này hướng dẫn cài đặt database PostgreSQL, chạy migration và seed dữ liệu mô phỏng phục vụ thuyết trình cho nhánh `demo/locker-door-simulator`.

---

## 1. Cài đặt môi trường & Database PostgreSQL

### 1.1. Yêu cầu công cụ
- **.NET SDK 8.x** (`dotnet --version`)
- **PostgreSQL 15+** (local hoặc Supabase PostgreSQL)
- **EF Core CLI 8.0.11** (giữ đúng bản 8.x, không nâng lên 9.x):
  ```bash
  dotnet tool update --global dotnet-ef --version 8.0.11
  dotnet ef --version
  ```

### 1.2. Tạo Database trên PostgreSQL local
Đăng nhập PostgreSQL (hoặc pgAdmin / `psql`) và tạo database `smart_locking_dev`:

```sql
CREATE DATABASE smart_locking_dev;
```

*(Hoặc chạy nhanh qua Docker nếu chưa cài PostgreSQL trực tiếp trên máy:)*

```bash
docker run -d \
  --name smart-locking-postgres \
  -e POSTGRES_USER=postgres \
  -e POSTGRES_PASSWORD=postgres \
  -e POSTGRES_DB=smart_locking_dev \
  -p 5432:5432 \
  postgres:16
```

### 1.3. Cấu hình `appsettings.Development.json`
File `smart-locking-be.API/appsettings.Development.json` được `.gitignore`, cần tự tạo ở máy local:

```powershell
# Windows PowerShell
Copy-Item smart-locking-be.API/appsettings.json smart-locking-be.API/appsettings.Development.json
```

```bash
# macOS / Linux / Git Bash
cp smart-locking-be.API/appsettings.json smart-locking-be.API/appsettings.Development.json
```

Cập nhật tối thiểu `ConnectionStrings` và `Jwt` trong `smart-locking-be.API/appsettings.Development.json`:

```json
{
  "ConnectionStrings": {
    "DefaultConnection": "Host=localhost;Port=5432;Database=smart_locking_dev;Username=postgres;Password=postgres"
  },
  "Jwt": {
    "Key": "development-only-secret-key-please-change-32-bytes",
    "Issuer": "smart-locking-be",
    "Audience": "smart-locking-clients"
  }
}
```

*(Thay `Username`, `Password`, `Database` đúng theo thông số PostgreSQL trên máy bạn. Cũng có thể truyền qua biến môi trường `ConnectionStrings__DefaultConnection`.)*

---

## 2. Chạy Migration để tạo Schema & Seed Data

> **Quan trọng với DB trắng hoàn toàn:** `LocalDevSeeder` chỉ tự tạo `SystemPolicy` khi bảng `"User"` đang rỗng. Nếu chạy thẳng `dotnet ef database update` lên bản mới nhất ngay từ đầu, migration demo sẽ chèn 2 user mẫu vào `"User"` trước khiến `LocalDevSeeder` bỏ qua tạo `SystemPolicy` (lúc đó `BOX-DEMO-0842`, `BOX-DEMO-0851` và kịch bản gửi hàng mới sẽ thiếu `SystemPolicy`). Hãy chạy đúng 3 bước dưới đây nếu cài DB mới từ đầu.

### 2.1. Trường hợp DB mới tạo (trống hoàn toàn)

1. **Restore & tạo schema (trước migration demo):**
   ```bash
   dotnet restore smart-locking-be.sln

   dotnet ef database update 20261206041137_AddFixedCompartmentsAndReturnRecipient \
     --project smart-locking-be.Infrastructure \
     --startup-project smart-locking-be.API
   ```
2. **Khởi động API 1 lần để `LocalDevSeeder` tạo `SystemPolicy` & tài khoản dev, rồi nhấn `Ctrl+C` để dừng:**
   ```bash
   dotnet run --project smart-locking-be.API --launch-profile http
   ```
   *(Hoặc dùng tool `dotnet run --project tools/SmartLocking.DemoSeeder -- --apply` nếu muốn seed bộ dữ liệu đầy đủ 41 bảng.)*
3. **Apply migration dữ liệu demo (`20261209151547_SeedDemoLockerSimulatorData`):**
   ```bash
   dotnet ef database update \
     --project smart-locking-be.Infrastructure \
     --startup-project smart-locking-be.API
   ```
   Lúc này bảng `"SystemPolicy"` đã có dữ liệu nên migration sẽ seed đủ: `DEMO-A`, `DEMO-B`, 5 ngăn tủ, 2 cư dân mẫu, **2 kiện hàng mẫu (`BOX-DEMO-0842`, `BOX-DEMO-0851`)** và 3 `LockerEvent`.

### 2.2. Trường hợp DB đã có sẵn `SystemPolicy` (hoặc cần sửa nếu lỡ chạy thẳng `database update` trên DB trắng)

- Nếu DB **đã có** `SystemPolicy`, chỉ cần chạy:
  ```bash
  dotnet ef database update \
    --project smart-locking-be.Infrastructure \
    --startup-project smart-locking-be.API
  ```
- Nếu lỡ chạy thẳng `dotnet ef database update` trên DB trắng khiến chưa có `SystemPolicy`, rollback 1 bước về `20261206041137_AddFixedCompartmentsAndReturnRecipient`, chạy API 1 lần cho `LocalDevSeeder` tạo `SystemPolicy`, dừng API rồi `dotnet ef database update` lại:
  ```bash
  dotnet ef database update 20261206041137_AddFixedCompartmentsAndReturnRecipient \
    --project smart-locking-be.Infrastructure \
    --startup-project smart-locking-be.API

  # Chạy API 1 lần (dotnet run --project smart-locking-be.API --launch-profile http) rồi Ctrl+C

  dotnet ef database update \
    --project smart-locking-be.Infrastructure \
    --startup-project smart-locking-be.API
  ```

### 2.3. Rollback Migration Demo

```bash
dotnet ef database update 20261206041137_AddFixedCompartmentsAndReturnRecipient \
  --project smart-locking-be.Infrastructure \
  --startup-project smart-locking-be.API
```

---

## 3. Chi tiết Migration & Dữ liệu được Seed

- **Migration ID:** `20261209151547_SeedDemoLockerSimulatorData`
- **File:** `smart-locking-be.Infrastructure/Persistence/Migrations/20261209151547_SeedDemoLockerSimulatorData.cs`
- **Tính chất:** Pure SQL data migration (`INSERT ... ON CONFLICT` trong `Up`, `DELETE` đúng các ID seed trong `Down`), không làm thay đổi schema bảng.
- **Idempotency:** An toàn khi chạy trên DB đã có dữ liệu; các bản ghi `Locker` và `LockerCompartment` demo sẽ được cập nhật về `ConnectionStatus = 'Online'` và `DoorStatus = 'Closed'`.

### 3.1. Tủ Locker (`"Locker"`)

| Id | Code | DeviceIdentifier | Số ngăn | OperationalStatus | ConnectionStatus | Địa chỉ |
| :--- | :--- | :--- | :---: | :--- | :--- | :--- |
| `d0000000-0000-0000-0000-000000000001` | `DEMO-A` | `DEMO-309228` | 4 | `Operational` | `Online` | Sảnh chính Tòa FPT Plaza 1 · Khu đô thị FPT City (Demo 4 ngăn) |
| `d0000000-0000-0000-0000-000000000002` | `DEMO-B` | `DEMO-1A0844` | 1 | `Operational` | `Online` | Sảnh phụ Tòa FPT Plaza 2 · Khu đô thị FPT City (Demo 1 ngăn) |

### 3.2. Ngăn tủ (`"LockerCompartment"`)

| Id | Locker (`Code`) | Code | HardwareCode | HardwareChannel | OperationalStatus | DoorStatus |
| :--- | :--- | :--- | :--- | :---: | :--- | :--- |
| `d1000000-0000-0000-0000-000000000001` | `DEMO-A` | `A01` | `DEMO-CH-01` | 1 | `Operational` | `Closed` |
| `d1000000-0000-0000-0000-000000000002` | `DEMO-A` | `A02` | `DEMO-CH-02` | 2 | `Operational` | `Closed` |
| `d1000000-0000-0000-0000-000000000003` | `DEMO-A` | `A03` | `DEMO-CH-03` | 3 | `Operational` | `Closed` |
| `d1000000-0000-0000-0000-000000000004` | `DEMO-A` | `A04` | `DEMO-CH-04` | 4 | `Operational` | `Closed` |
| `d1000000-0000-0000-0000-000000000005` | `DEMO-B` | `B01` | `DEMO-CH-01` | 1 | `Operational` | `Closed` |

### 3.3. Cư dân mẫu (`"User"` & `"ResidentProfile"`)

| User Id | ResidentProfile Id | Họ tên | Email | SĐT | Tủ đăng ký | ApprovalMode |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `d2000000-0000-0000-0000-000000000001` | `d3000000-0000-0000-0000-000000000001` | Nguyễn Minh Khôi | `demo.khoi@boxora.local` | `0909888001` | `DEMO-A` | `Auto` |
| `d2000000-0000-0000-0000-000000000002` | `d3000000-0000-0000-0000-000000000002` | Trần Thảo Vy | `demo.vy@boxora.local` | `0909888002` | `DEMO-A` | `Auto` |

> Lưu ý: `PasswordHash` của 2 user mẫu là `'DEMO_SEED_HASH'` (chỉ dùng để hiển thị thông tin người nhận kiện hàng trên simulator, không dùng để đăng nhập).

### 3.4. Yêu cầu giao hàng & Kiện hàng mẫu (`"DeliveryRequest"` & `"Parcel"`)

*(Chỉ tạo khi bảng `"SystemPolicy"` đã có ít nhất 1 bản ghi)*

| DeliveryRequest Id | Parcel Id | ParcelCode | Ngăn tủ | Người nhận | Status (`Parcel`) |
| :--- | :--- | :--- | :---: | :--- | :--- |
| `d4000000-0000-0000-0000-000000000001` | `d5000000-0000-0000-0000-000000000001` | `BOX-DEMO-0842` | `A02` | Nguyễn Minh Khôi (`0909888001`) | `Stored` |
| `d4000000-0000-0000-0000-000000000002` | `d5000000-0000-0000-0000-000000000002` | `BOX-DEMO-0851` | `A03` | Trần Thảo Vy (`0909888002`) | `Stored` |

### 3.5. Nhật ký sự kiện khởi tạo (`"LockerEvent"`)

- `d6000000-0000-0000-0000-000000000001`: `ConnectionChanged` (`Offline` → `Online`) cho tủ `DEMO-A`.
- `d6000000-0000-0000-0000-000000000002`: `DoorChanged` (`Unknown` → `Closed`) cho ngăn `A01`.
- `d6000000-0000-0000-0000-000000000003`: `ConnectionChanged` (`Offline` → `Online`) cho tủ `DEMO-B`.

---

## 4. Chạy Backend & API Simulator (môi trường Development)

```bash
dotnet run --project smart-locking-be.API --launch-profile http
```

- Local API URL: `http://localhost:5005`
- Swagger UI: `http://localhost:5005/swagger`
- Controller simulator: `smart-locking-be.API/Controllers/DemoLockerSimulatorController.cs`
- Base route: `/api/demo/locker-simulator` (trả về HTTP `404` ngoài môi trường `Development`)
- Reset dữ liệu demo: `POST /api/demo/locker-simulator/lockers/{lockerId}/reset` đưa tủ về `Online`, đóng tất cả cửa về `Closed`, khôi phục `BOX-DEMO-0842` và `BOX-DEMO-0851` về `Stored`, và đánh dấu `Removed` các kiện `BOX-DEMO-*` phát sinh thêm trong lúc demo.

### Chạy Frontend Simulator khớp với nhánh này
- Repo FE: `https://github.com/vohai04/smart-locker` (nhánh `main`)
- Cài & chạy local:
  ```bash
  npm install
  npm run dev
  ```
- Mặc định FE gọi về `http://localhost:5005` (hoặc cấu hình `VITE_API_BASE_URL` trong `.env` theo `.env.example`).
- Mở trang mô phỏng tại: `http://localhost:5173/demo/locker-test`
