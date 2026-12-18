# Hướng dẫn Cài đặt & Gỡ cài đặt WattScope (`INSTALL_GUIDE.md`)

**Phiên bản:** `1.0.0` | **Hệ điều hành:** Windows 10 / Windows 11 64-bit (`win-x64`)  
**Yêu cầu hệ thống:** Microsoft **.NET 8 Desktop Runtime (x64)** (`8.0.x` trở lên).

---

## 1. Các gói phát hành (`dist/`)

| Gói | Mô tả | Đối tượng sử dụng |
|---|---|---|
| `WattScopeSetup.exe` | Trình cài đặt & gỡ cài đặt đồ họa WPF + CLI độc lập (nhúng sẵn toàn bộ payload). | Người dùng muốn cài vào Windows, tạo shortcut, bật tự khởi động hoặc Windows Service. |
| `WattScope-Portable.zip` | Bản Portable giải nén chạy ngay (`portable.flag` có sẵn). | Người dùng muốn lưu toàn bộ DB (`./data/wattscope.db`), logs & cấu hình trong thư mục riêng. |
| `WattScope.exe` & `WattScope.BackgroundService.exe` | Bộ thực thi single-file Release trực tiếp. | Triển khai nhanh hoặc chạy thử nghiệm độc lập. |

---

## 2. Cài đặt bằng Trình cài đặt (`WattScopeSetup.exe`)

### Cách A: Giao diện đồ họa (WPF Wizard)
1. Chạy `WattScopeSetup.exe` (chọn **Run as Administrator** nếu muốn cài `WattScopeService` chạy nền Session 0 đọc thêm cảm biến phần cứng).
2. Chọn thư mục cài đặt (mặc định `%LocalAppData%\WattScope\App` cho user thường hoặc `C:\Program Files\WattScope` khi chạy Admin).
3. Tùy chọn:
   - **Desktop / Start Menu shortcuts**
   - **Start WattScope minimized with Windows** (`HKCU\...\Run`)
   - **Install & start Windows Service** (chỉ khả dụng khi có quyền Administrator)
   - **Portable mode** (tạo `portable.flag` để lưu DB trong `./data`)
4. Nhấn **Install**.

### Cách B: Cài đặt tự động qua dòng lệnh (CLI / Unattended)
```powershell
# Cài đặt chuẩn cho người dùng hiện tại + tự khởi động
.\WattScopeSetup.exe --install --dir "C:\Users\<User>\AppData\Local\WattScope\App" --autostart --desktop-shortcut --silent

# Cài đặt toàn hệ thống kèm Windows Service (chạy PowerShell quyền Admin)
.\WattScopeSetup.exe --install --dir "C:\Program Files\WattScope" --service --desktop-shortcut --silent
```

---

## 3. Sử dụng Bản Portable (`WattScope-Portable.zip`)
1. Giải nén `WattScope-Portable.zip` vào thư mục bất kỳ (ví dụ `D:\Tools\WattScope`).
2. Kiểm tra có tệp `portable.flag` nằm cạnh `WattScope.exe`.
3. Chạy `WattScope.exe`. Ứng dụng tự động khởi chạy `WattScope.BackgroundService.exe --user-mode --portable` nếu chưa có dịch vụ nền nào đang chạy.
4. Dữ liệu lịch sử, log và sao lưu được lưu hoàn toàn trong `.\data\wattscope.db`.

---

## 4. Gỡ cài đặt Sạch (Giữ hoặc Xóa Lịch sử Điện năng)

WattScope hỗ trợ 2 chế độ gỡ cài đặt rõ ràng:
- **Từ Settings / Control Panel -> Programs and Features:** Chọn **WattScope – PC Energy Monitor** -> **Uninstall** (gọi `WattScopeUninstall.exe`).
- **Trên giao diện Uninstall:** Chọn giữa:
  1. **Keep user history database (`wattscope.db`) & settings** — Xóa chương trình, shortcut và service nhưng giữ nguyên dữ liệu đo lịch sử.
  2. **Delete all data** — Xóa sạch cả ứng dụng lẫn `wattscope.db`, logs, backups và secrets.
- **Qua dòng lệnh (CLI):**
```powershell
# Gỡ cài đặt nhưng GIỮ lại dữ liệu lịch sử & cấu hình
.\WattScopeUninstall.exe --uninstall --dir "<InstallDir>" --keep-data --silent

# Gỡ cài đặt và XÓA SẠCH toàn bộ dữ liệu
.\WattScopeUninstall.exe --uninstall --dir "<InstallDir>" --purge-data --silent
```

---

## 5. Khởi chạy Dịch vụ Nền Thủ công (Tùy chọn)
```powershell
# Chế độ User-Mode chỉ định thư mục dữ liệu riêng
.\WattScope.BackgroundService.exe --user-mode --data-dir "C:\Temp\WattScopeData"
```
> **Lưu ý bảo mật:** WattScope **không** yêu cầu tắt Secure Boot, Memory Integrity (HVCI) hay Windows Defender. Ở chế độ người dùng thường, CPU RAPL vẫn đọc trực tiếp qua `Windows Energy Meter` và GPU NVIDIA qua `nvml.dll`.
