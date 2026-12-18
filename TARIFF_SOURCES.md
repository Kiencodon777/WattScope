# TARIFF_SOURCES.md — Nguồn Biểu giá Điện Việt Nam & Chính sách Cập nhật An toàn

**Phiên bản:** 1.0  
**Module triển khai:** `WattScope.TariffUpdater` (`net8.0`)

---

## 1. Nguồn Dữ liệu Chính thức Được Phép Truy cập

`EvnTariffUpdater` chỉ chấp nhận kết nối **HTTPS** có xác minh chứng chỉ TLS đầy đủ (tuyệt đối không tắt `ServerCertificateCustomValidationCallback`) tới danh sách tên miền chính thức sau:

| Tên miền | Đơn vị chủ quản | Vai trò |
|---|---|---|
| `evn.com.vn` (`www.evn.com.vn`) | Tập đoàn Điện lực Việt Nam (EVN) | Nguồn chính biểu giá bán lẻ điện sinh hoạt |
| `cskh.evnspc.vn` | Tổng công ty Điện lực miền Nam (EVNSPC) | Nguồn đối chiếu CSKH khu vực phía Nam |
| `moit.gov.vn` | Bộ Công Thương (MOIT) | Nguồn công bố Quyết định giá bán lẻ điện |
| `chinhphu.vn` | Cổng Thông tin Điện tử Chính phủ | Nguồn văn bản pháp quy / thông cáo chính thức |
| `baochinhphu.vn` | Báo Điện tử Chính phủ | Nguồn tin công bố biểu giá và quyết định áp dụng |

Ngoài ra hỗ trợ tệp manifest JSON cục bộ có kiểm tra hàm băm SHA-256 (`LocalManifestPath` với `TariffManifestEnvelope`).

---

## 2. Trạng thái Tham chiếu Nội bộ vs Xác minh Trực tuyến

- Mặc định khi khởi chạy lần đầu hoặc ở môi trường ngoại tuyến, hệ thống nạp `EvnReferenceSeeds.CreateDecision2892ReferenceSeed()` (`EVN-2892-QD-BCT-2026-11-01`).
- Bản tham chiếu này mang nhãn bắt buộc:
  - `SourceKind = TariffSourceKind.EmbeddedReferenceSeed`
  - `VerifiedFromOfficialWeb = false`
  - Giao diện hiển thị cảnh báo **`Reference Seed — Live Web Verification Pending / NOT VERIFIED`** cho tới khi `CheckForUpdatesAsync()` tải và xác thực thành công biểu giá trực tuyến từ một trong các tên miền chính thức ở Mục 1.

---

## 3. Cơ chế Tải, Phân tích & Kiểm tra Fail-Closed

1. **Giới hạn mạng & phục hồi:**
   - Timeout mỗi yêu cầu: `15 giây` (`RequestTimeout = TimeSpan.FromSeconds(15)`).
   - Retry kèm exponential backoff (`InitialBackoff * 2^attempt`).
   - Tự động bỏ qua kiểm tra nếu đã xác minh trong vòng `24 giờ` (trừ khi `force: true`).
2. **Bảo mật phân tích nội dung (`TariffHtmlParser`):**
   - Loại bỏ hoàn toàn thẻ `<script>`, `<style>` và HTML markup bằng bộ phân tích văn bản thuần xác định; **không** dùng trình duyệt nhúng và **không** thực thi bất kỳ mã/script tải về nào.
3. **Bộ kiểm tra Fail-Closed (`TariffScheduleValidator`):**
   Mọi biểu giá từ web hoặc manifest phải thỏa mãn tất cả điều kiện sau mới được chấp nhận:
   - `Tiers.Count >= 4`
   - Đánh số bậc liên tục `1..N`, bậc 1 bắt đầu tại `0 kWh`, các ngưỡng đơn điệu tăng và liên tiếp (`tier[i].FromKwhInclusive == tier[i-1].ToKwhExclusive`), bậc cuối mở (`ToKwhExclusive == null`)
   - Đơn giá mỗi bậc nằm trong `[500 .. 15,000] đ/kWh`
   - Thuế suất `VatRate` nằm trong `[0.00 .. 0.20]`
   - `EffectiveFromUtc` hợp lệ trong `[2010-01-01 .. 2100-01-01]`
   - `ContentSha256` là chuỗi hex SHA-256 64 ký tự hợp lệ
4. **Chính sách ngoại tuyến & bảo vệ lịch sử:**
   - Nếu nội dung tải về sai định dạng hoặc không qua kiểm tra -> trả về `TariffUpdateStatus.UnverifiedRejected` và giữ nguyên biểu giá hợp lệ trước đó.
   - Nếu không có mạng -> trả về `TariffUpdateStatus.OfflineCachedFallback` dùng bản cache hợp lệ gần nhất hoặc bản tham chiếu nội bộ.
   - Tuyệt đối không tự động sửa đổi hay tính lại các kỳ hóa đơn lịch sử đã chốt.
