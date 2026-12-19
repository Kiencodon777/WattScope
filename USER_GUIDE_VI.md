# Hướng dẫn sử dụng WattScope V2 (`USER_GUIDE_VI.md`)

Chào bạn! **WattScope V2** giúp bạn theo dõi xem máy tính (và màn hình) đang tốn bao nhiêu Watt điện, quy ra bao nhiêu tiền mỗi giờ và cuối tháng theo đúng biểu giá điện Việt Nam (EVN) — gọn nhẹ, dễ hiểu và không làm nặng máy khi chơi game hay làm việc.

---

## 1. Bắt đầu nhanh trong 1 phút

1. **Chạy ứng dụng:** Mở `WattScope.exe` (hoặc cài đặt bằng `WattScopeSetup.exe`).
   - Lần đầu cài mới, màn hình hướng dẫn **3 bước** sẽ giúp bạn chọn ngôn ngữ (`Tiếng Việt`), loại nguồn máy tính (**PSU**), và chế độ chạy nền.
   - Nếu bạn nâng cấp từ **WattScope V1**, toàn bộ dữ liệu lịch sử cũ được giữ nguyên tự động.
2. **Chọn đúng bộ nguồn (PSU) để số tiền sát thực tế:**
   - Vào **Cài đặt → Bộ nguồn (PSU)**.
   - Nếu bạn chưa biết rõ máy mình dùng nguồn gì, WattScope mặc định an toàn ở mức **`Generic 450W (~72%)`** và hiện nhãn **`Chưa hiệu chỉnh`**. Nếu biết nguồn máy là `80 PLUS Bronze` hoặc `Gold`, hãy chọn tương ứng rồi bấm **Lưu cấu hình**.

---

## 2. Làm quen 5 trang chính (bên trái màn hình)

1. **Tổng quan:**
   - Xem ngay **Tổng công suất (W)**, tốc độ tốn tiền hiện tại (**đ/giờ**), điện năng **Hôm nay**, **Tháng này**, và **Dự kiến cuối tháng** (khi máy đã chạy đủ ít nhất `24 giờ` hoặc `2 ngày` có dữ liệu).
   - Bấm các tab trên biểu đồ (**Trực tiếp / Hôm nay / 7 ngày / Tháng này**) và rê chuột lên đường biểu đồ để xem từng mốc thời gian.
2. **Thiết bị:**
   - Nhìn **Sơ đồ luồng công suất**: `Linh kiện bên trong (DC) + Tổn hao bộ nguồn + Màn hình = Tổng công suất`.
   - Bấm vào từng thẻ linh kiện (CPU, Card đồ họa, Màn hình, RAM, Ổ cứng...) để xem nhiệt độ, xung nhịp và **Độ tin cậy** (nhãn **`Cảm biến phần cứng`** là đọc trực tiếp từ chip, nhãn **`Ước tính`** là tính theo mô hình).
3. **Lịch sử:**
   - Xem lại quá trình tiêu thụ theo ngày hoặc chọn **Tùy chỉnh** khoảng ngày cần tra cứu.
   - Đổi đơn vị xem nhanh giữa **W** (công suất), **kWh** (số điện) và **đ** (tiền).
   - *Lưu ý:* Khoảng thời gian máy tắt hoặc ngủ sẽ hiện vùng xám **"Nghỉ / Tắt máy / Thiếu dữ liệu"** — WattScope không tự cộng tiền cho lúc máy tắt.
4. **Tiền điện:**
   - Chọn **EVN bậc thang (mặc định)** nếu muốn tính theo 5 bậc giá nhà nước (+ VAT 8%), hoặc chọn **Giá cố định / Phòng trọ** để nhập đúng giá điện bạn đang trả mỗi số (ví dụ `3.500 đ/kWh`).
   - Nhập **Ngân sách PC tối đa (đ/tháng)** để nhận cảnh báo khi chạm ngưỡng `80%` và `100%`.
   - Bấm **Kiểm tra biểu giá EVN mới nhất** để đối chiếu trực tuyến với trang chính thức của EVNSPC (`2892/QĐ-BCT`).
   - Kéo xuống dưới để dùng bảng **Mô phỏng thay đổi chi phí (What-If)** khi muốn thử xem bật máy thêm vài tiếng hoặc nâng card đồ họa sẽ tốn thêm bao nhiêu tiền một tháng.
5. **Cài đặt:**
   - Đổi giao diện **Tối (Dark)** / **Sáng (Light)** hoặc bấm nhanh nút **`☀ / ☾`** ở góc trên bên phải.
   - Đổi ngôn ngữ **Tiếng Việt / English** hoặc bấm nhanh nút **`VI / EN`**.
   - Bật **Mini Monitor** nếu muốn một ô nhỏ nổi ở góc màn hình để vừa làm việc/chơi game vừa liếc xem số Watt.
   - Bật **Tự giảm hiệu ứng khi chơi game toàn màn hình** để Windows mượt tối đa khi vào game.

---

## 3. Hai nút tiết kiệm RAM cực kỳ hữu ích (`Cài đặt` hoặc biểu tượng Khay hệ thống)

WattScope V2 tách riêng **phần thu thập chạy nền (`WattScope.BackgroundService`)** và **cửa sổ giao diện (`WattScope.exe`)**:

- **Đóng cửa sổ `X` (thu xuống khay hệ thống):** Giao diện biến mất khỏi màn hình, CPU và đọc đĩa của cửa sổ UI giảm về **`0%`**, máy vẫn đo ngầm bình thường. Muốn mở lại chỉ cần bấm icon WattScope ở khay đồng hồ góc phải Windows (hoặc mở lại `WattScope.exe`).
- **Thoát hoàn toàn UI (giữ dịch vụ nền):** Tắt hẳn tiến trình giao diện để giải phóng toàn bộ ~`195 MB` RAM, trong khi dịch vụ nền nhẹ (~`65–130 MB`) vẫn ghi số điện chính xác từng giây.
- **Dừng giám sát:** Tạm ngưng đo đạc bất cứ lúc nào nếu bạn muốn.

---

## 4. Mẹo đọc nhanh trạng thái cho người dùng mới

- **Cảm biến phần cứng:** Số liệu đọc thẳng từ cảm biến CPU/GPU (sai số thấp, ~`4–5%`).
- **Ước tính / Chưa hiệu chỉnh:** Tính toán từ độ sáng màn hình, mức dùng RAM/ổ cứng hoặc hiệu suất nguồn giả định — rất tốt để theo dõi xu hướng hằng ngày, và sẽ chính xác hơn nữa nếu bạn chọn đúng công suất nguồn PSU của máy trong **Cài đặt**.
- **Cơ bản / Nâng cao (thanh trên cùng):** Bình thường bạn chỉ cần để **Cơ bản** cho gọn mắt; bật **Nâng cao** khi muốn xem điện năng theo từng ứng dụng, chẩn đoán cảm biến hoặc xuất file CSV/JSON.
