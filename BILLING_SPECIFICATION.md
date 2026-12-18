# BILLING_SPECIFICATION.md — Đặc tả Tính Tiền Điện Việt Nam (EVN)

**Phiên bản:** 1.0  
**Module triển khai:** `WattScope.BillingEngine` (`net8.0`)  
**Chuẩn vùng & múi giờ:** `vi-VN`, `Asia/Ho_Chi_Minh` (`UTC+7`), đơn vị `W / Wh / kWh / VNĐ`

---

## 1. Biểu giá Tham chiếu Tích hợp (`EVN-2892-QD-BCT-2026-11-01`)

Khởi tạo bởi `EvnReferenceSeeds.CreateDecision2892ReferenceSeed()`:
- **Trạng thái xác minh:** `SourceKind = EmbeddedReferenceSeed`, `VerifiedFromOfficialWeb = false` cho đến khi `WattScope.TariffUpdater` xác minh thành công qua HTTPS từ nguồn chính thức EVN/MOIT/Chính phủ.
- **Hiệu lực tham chiếu:** `01/11/2026 00:00:00 +07:00` (`2026-10-31T17:00:00Z`).
- **Thuế GTGT (VAT):** `8%` (`0.08m`).
- **Giá bình quân tham chiếu:** `2,159.9037 đ/kWh` (chưa VAT).

| Bậc | Khoảng tiêu thụ (kWh) | Đơn giá chưa VAT (đ/kWh) | Tiền tích lũy tại mốc trên (chưa VAT) |
|---|---|---|---|
| Bậc 1 | `0 – 100` | `1,901` | `100 kWh` = `190,100 đ` |
| Bậc 2 | `> 100 – 200` | `2,289` | `200 kWh` = `419,000 đ` |
| Bậc 3 | `> 200 – 400` | `2,894` | `400 kWh` = `997,800 đ` |
| Bậc 4 | `> 400 – 700` | `3,456` | `700 kWh` = `2,034,600 đ` |
| Bậc 5 | `> 700` | `3,844` | `2,034,600 + (E - 700) × 3,844 đ` |

---

## 2. Các Chế độ Tính Tiền (`BillingCalculationMode`)

Toàn bộ phép tính bậc thang và VAT sử dụng kiểu `decimal` chính xác thập phân:

1. **`EvnProgressive`:** Tính lũy tiến trực tiếp trên `TotalPcEnergyKwh` qua các bậc giá hiện hành.
2. **`FixedRate`:** `TotalPcEnergyKwh × FixedRateVnd` (ví dụ `3,000 đ/kWh` cho phòng trọ/giá cố định), hỗ trợ bật/tắt VAT (`IncludeVat`).
3. **`AverageReference`:** `TotalPcEnergyKwh × AverageReferenceRateVnd` (mặc định `2,159.9037 đ/kWh`).
4. **`HouseholdIncremental` (Tích hợp điện hộ gia đình):**
   $$\text{PC\_Cost}_{\text{exVAT}} = \text{HouseholdBill}(E_{\text{base}} + E_{\text{PC}}) - \text{HouseholdBill}(E_{\text{base}})$$
   Mỗi bậc trong `TierBreakdown` phản ánh phần kWh và chi phí tăng thêm do PC đẩy vào bậc tương ứng.

---

## 3. Đổi Giá / Đổi VAT / Đổi Số Bậc Giữa Kỳ (`MidCycleSubPeriods`)

Khi một kỳ hóa đơn `[CycleStartDate, CycleEndDate]` có $M$ phân đoạn liên tiếp $k = 1 \dots M$:
1. Số ngày phân đoạn: $d_k = \text{End}_k.\text{DayNumber} - \text{Start}_k.\text{DayNumber} + 1$, tổng ngày $D = \sum_{k=1}^M d_k$.
2. **Phân bổ sản lượng từng phân đoạn:**
   - Nếu người dùng nhập số chốt công tơ tại mốc chuyển (`ExactPcEnergyKwh` / `ExactBaseEnergyKwh`), dùng số thực tế đó; phần còn lại phân bổ theo tỷ lệ $d_k / D$.
3. **Chia tỷ lệ độ rộng bậc thang:**
   - Mỗi bậc có ngưỡng trên hữu hạn được nhân hệ số $f_k = d_k / D$: $\text{width}_{t,k} = (U_t - L_t) \cdot f_k$. Hỗ trợ linh hoạt thay đổi số lượng bậc giữa hai biểu giá (ví dụ 6 bậc chuyển sang 5 bậc).
4. **Quy tắc cộng và làm tròn cuối kỳ:**
   - Tính `exVat_k` và `vat_k = exVat_k × VatRate_k` ở dạng `decimal` **chưa làm tròn** cho từng phân đoạn.
   - Cộng tổng toàn kỳ trước khi làm tròn:
     - `TotalCostExVatVnd = Math.Round(sum(exVat_k), 0, MidpointRounding.AwayFromZero)`
     - `TotalCostIncVatVnd = Math.Round(sum(exVat_k + vat_k), 0, MidpointRounding.AwayFromZero)`
     - `VatVnd = TotalCostIncVatVnd - TotalCostExVatVnd`

---

## 4. Phân bổ Chi phí Theo Ngày Không Sai Số (`0 VNĐ Drift`)

Hỗ trợ cả kỳ hóa đơn lệch tháng dương lịch (ví dụ `15/01 -> 14/02`) và năm nhuận (`29/02`):
1. Tính chi phí biên theo sản lượng tích lũy từng ngày trong phân đoạn tương ứng:
   $$c^{\text{raw}}_d = \text{Bill}_k(E_{\text{base},k} + E_{\text{PC,cum},d}) - \text{Bill}_k(E_{\text{base},k} + E_{\text{PC,cum},d-1})$$
2. Áp dụng phương pháp **Largest Remainder (Hamilton)** riêng cho `CostExVatVnd` (khớp `TotalCostExVatVnd`) và `VatVnd` (khớp `VatVnd`), sau đó đặt `CostIncVatVnd = CostExVatVnd + VatVnd`.
3. **Bất biến kiểm chứng:**
   $$\sum_{d} \text{DailyCostExVatVnd}_d \equiv \text{TotalCostExVatVnd}, \quad \sum_{d} \text{DailyCostIncVatVnd}_d \equiv \text{TotalCostIncVatVnd}$$
   Sai lệch làm tròn theo kỳ luôn bằng **`0 VNĐ`**.
