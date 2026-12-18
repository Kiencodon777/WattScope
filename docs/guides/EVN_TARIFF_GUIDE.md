# EVN_TARIFF_GUIDE.md — Hướng dẫn Thiết lập & Cập nhật Biểu giá Điện EVN

Hướng dẫn này mô tả cách cấu hình biểu giá điện, kiểm tra trạng thái xác minh, áp dụng thuế VAT và tính tiền điện theo hộ gia đình trong **WattScope**.

---

## 1. Hiểu rõ nhãn "Reference Seed" và "Official Verified"

Khi mới cài đặt, WattScope sử dụng bộ giá tham chiếu tích hợp `EVN-2892-QD-BCT-2026-11-01`:
- Bậc 1 (`0 – 100 kWh`): `1,901 đ/kWh`
- Bậc 2 (`101 – 200 kWh`): `2,289 đ/kWh`
- Bậc 3 (`201 – 400 kWh`): `2,894 đ/kWh`
- Bậc 4 (`401 – 700 kWh`): `3,456 đ/kWh`
- Bậc 5 (`> 700 kWh`): `3,844 đ/kWh`
- Giá bình quân tham chiếu: `2,159.9037 đ/kWh` | VAT mặc định: `8%`

Nếu máy chưa kết nối Internet hoặc cổng thông tin EVN thay đổi cấu trúc trang, biểu giá này hiển thị nhãn **`NOT VERIFIED` (Tham chiếu nội bộ — chờ xác minh trực tuyến)**. Khi bấm **Kiểm tra cập nhật biểu giá** ở trang **Biểu giá EVN (Tariff Manager)** và xác minh HTTPS thành công từ `evn.com.vn` / `moit.gov.vn` / `chinhphu.vn`, nhãn sẽ chuyển sang **`Đã xác minh từ nguồn chính thức`**.

---

## 2. Chọn chế độ tính tiền phù hợp

1. **Biểu giá bậc thang EVN (`EvnProgressive`):** Phù hợp khi muốn xem riêng chi phí PC tính từ `0 kWh` theo 5 bậc EVN.
2. **Tích hợp điện hộ gia đình (`HouseholdIncremental`):** Khuyến nghị nếu máy tính dùng chung công tơ điện gia đình. Nhập sản lượng nền gia đình ước tính (`BaseHouseholdMonthlyKwh`, ví dụ `250 kWh/tháng`) để WattScope tính đúng chi phí biên:
   `Tiền điện PC = Hóa đơn(Nền + PC) - Hóa đơn(Nền)`.
3. **Giá cố định (`FixedRate`):** Phù hợp cho nhà trọ hoặc văn phòng thu theo đơn giá cố định (ví dụ `3,000 đ/kWh` hoặc `3,500 đ/kWh`), có thể bật/tắt tùy chọn cộng VAT.
4. **Giá bình quân tham chiếu (`AverageReference`):** Tính nhanh theo đơn giá bình quân EVN.

---

## 3. Kỳ hóa đơn lệch tháng & đổi giá giữa kỳ

- **Kỳ hóa đơn linh hoạt (`BillingCycleStartDay`):** Nếu điện lực chốt công tơ vào ngày 15 hằng tháng, đặt ngày bắt đầu kỳ là `15`. Toàn bộ biểu đồ chi phí ngày và dự báo tháng sẽ tự động căn theo chu kỳ `15/MM -> 14/(MM+1)`.
- **Đổi giá / đổi VAT giữa kỳ:** WattScope tự động chia kỳ hóa đơn thành các phân đoạn liên tiếp theo ngày hiệu lực, chia tỷ lệ độ rộng từng bậc theo số ngày thực tế và tổng hợp số tiền chưa làm tròn trước khi làm tròn VNĐ cuối kỳ.

---

## 4. Nhập biểu giá tùy chỉnh ngoại tuyến (Manifest JSON)

Trong môi trường mạng nội bộ không có Internet, bạn có thể cung cấp tệp manifest JSON kèm mã kiểm tra `ExpectedSha256` chuẩn 64 ký tự hex. WattScope chỉ nạp tệp khi chữ ký SHA-256 khớp hoàn toàn và tất cả ngưỡng bậc, đơn giá (`500..15,000 đ/kWh`), và VAT (`0..20%`) vượt qua kiểm tra fail-closed.
