# QUY TẮC PHÁT TRIỂN DỰ ÁN MSCTOOLS (WORKSPACE RULES)

> [!CRITICAL]
> **QUY TẮC TỐI THƯỢNG (CORE CONSTRAINT):**
> **TUYỆT ĐỐI KHÔNG TỰ Ý SỬA MÃ NGUỒN VÀ ĐÓNG GÓI BỘ CÀI KHI CHƯA ĐƯỢC SỰ ĐỒNG Ý CỦA USER.**

---

## 1. PHẠM VI ÁP DỤNG
Quy tắc này áp dụng cho mọi tương tác trong dự án `MscTools`, bao gồm:
- Toàn bộ mã nguồn C# và XAML (`.cs`, `.xaml`).
- Tệp cấu hình dự án (`.csproj`, `.slnx`, `.addin`).
- Các script tự động hóa (`.ps1`, `.bat`).
- Tiến trình biên dịch và xuất gói cài đặt vào thư mục `release/` (`dotnet build`, đóng gói installer).

---

## 2. NGUYÊN TẮC BẮT BUỘC (MANDATORY RULES)

### ❌ Những điều TUYỆT ĐỐI CẤM:
1. **Không tự ý sửa mã nguồn:** 
   - Không được tự ý dùng công cụ `edit_file` hoặc `write_file` để thay đổi logic, giao diện, hoặc cấu trúc tệp mã nguồn khi User chỉ mới nêu vấn đề hoặc hỏi câu hỏi.
2. **Không tự ý đóng gói / xuất bộ cài:** 
   - Không được tự động chạy lệnh build release hoặc chạy script đóng gói vào thư mục `release/` khi User chưa yêu cầu rõ ràng.
3. **Tuyệt đối không đoán mò Revit API:**
   - Dự án là viết add-in cho Revit. Khi chưa biết rõ hàm, thuộc tính, kiểu dữ liệu hoặc hành vi của đối tượng: BẮT BUỘC phải tra cứu tài liệu Revit API chính thức hoặc soi qua RevitLookup / RevitCortex MCP tool. TUYỆT ĐỐI CẤM ĐOÁN MÒ.
4. **Tuyệt đối không nuốt lỗi bằng `catch { }` rỗng:**
   - CẤM sử dụng `catch { }` rỗng hoặc bỏ qua ngoại lệ (silent failure). Mọi khối catch BẮT BUỘC phải ghi nhận exception thật (`ex.ToString()`) ra file log hoặc hiển thị qua `TaskDialog` khi debug để truy vết và khắc phục lỗi chính xác.

###  Quy trình làm việc chuẩn 4 bước:
1. **Bước 1: Động não, phân tích & Xác thực cách hiểu (Understanding First)**
   - Khi User nêu bất kỳ vấn đề, bài toán, hình ảnh hay ý tưởng nào: TUYỆT ĐỐI KHÔNG VỘI VÀNG ĐƯA GIẢI PHÁP NGAY.
   - Bắt buộc phải suy nghĩ thấu đáo, phân tích bản chất vấn đề, đưa ra góc nhìn và cách hiểu của mình về hiện trạng đó trước.
   - Hỏi User để kiểm chứng: *"Em đang nhìn nhận và hiểu vấn đề như thế này đã đúng ý anh chưa?"*.
2. **Bước 2: Đề xuất phương án kỹ thuật (Solution Proposal)**
   - CHỈ KHI User xác nhận đã hiểu đúng vấn đề, mới tiến hành đề xuất các phương án kỹ thuật, phân tích ưu/nhược điểm và khuyến nghị giải pháp tối ưu.
3. **Bước 3: Trao đổi & Chờ User duyệt phương án (Approval)**
   - Trình bày cụ thể các lựa chọn để User chốt phương án cuối cùng.
   - **DỪNG LẠI và CHỜ phản hồi từ User.** Không tự suy diễn sự im lặng hoặc câu hỏi là sự đồng ý.
4. **Bước 4: Chỉ thực thi khi có sự đồng ý rõ ràng (Execution)**
   - Chỉ khi User xác nhận rõ ràng (ví dụ: *"Đồng ý"*, *"Tiến hành đi"*, *"Sửa đi"*, *"Build nhé"*...), mới tiến hành chỉnh sửa mã nguồn và đóng gói bộ cài.
