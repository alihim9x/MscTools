# MscTools – Revit Add-in (hướng dẫn cho Claude Code)

Đọc file này + `AGENTS.md` + thư mục `docs/ai-memory/` trước khi làm bất cứ việc gì trong dự án.

@AGENTS.md

---

## 1. Quy tắc làm việc (BẮT BUỘC)

- **Trả lời bằng tiếng Việt**, xưng "em", gọi user là "anh".
- **Không tự ý sửa code / build DLL / đóng gói installer** khi chưa có sự đồng ý rõ ràng cho ĐÚNG thay đổi đó
  (kể cả sửa lỗi phát sinh trong tính năng đã duyệt). Quy trình 4 bước trong `AGENTS.md`:
  hiểu vấn đề → xác nhận cách hiểu → đề xuất phương án → chờ "duyệt / sửa đi / tiến hành" → mới sửa + build.
- **Không đoán Revit API**: tra `C:\Program Files\Autodesk\Revit 2025\RevitAPI.xml` (và bản 2027),
  RevitLookup hoặc RevitCortex MCP trước khi dùng hàm / thuộc tính chưa chắc.
- **Không `catch { }` rỗng**: mọi catch phải `Debug.WriteLine(ex.ToString())` và/hoặc ghi vào danh sách log `details`
  hiển thị cho user.
- **Không tự tạo trùng Dimension Type / family type** trong dự án Revit của user.
- **Test**: chỉ build DLL ra `bin\<version>\Release\`, user tự nạp bằng **Add-In Manager** để thử.
  KHÔNG copy/deploy DLL vào thư mục Addins của Revit, `%APPDATA%\MscTools`, thư mục AutoCAD; không thêm bước auto-deploy.
- Đóng gói `release\` / installer chỉ khi user yêu cầu rõ ràng.
- Khi thêm tính năng mới cho bản vẽ: log chi tiết từng bước (`[Tag mặt bằng]`, `[Căn chữ]`, `[Lỗi] ...`) để user gửi lại log khi test.

## 2. Build

```powershell
dotnet build MscTools.csproj -c Release -p:RevitVersion=2025 --no-restore
dotnet build MscTools.csproj -c Release -p:RevitVersion=2027 --no-restore
```

- Output: `bin\2025\Release\MscTool.dll`, `bin\2027\Release\MscTool.dll` (assembly `MscTool`, namespace gốc `ElementCoordinateExtractor`).
- `net10.0-windows`, WPF, x64, Nullable bật. Hằng biên dịch `REVIT2025` / `REVIT2027` (dùng `#if REVIT2027` cho API chỉ có ở 2027,
  ví dụ `IndependentTag.LeaderStartCondition` / `SetLeaderStart` / `GetLeaderStart`).
- Build 2025 sẽ tự build kèm 2027 (target `BuildRevit2027` trong csproj).
- HelixToolkit.Wpf 2.27.3 được nhúng vào `MscTool.dll` (nạp bởi `Services\EmbeddedAssemblyLoader.cs`), không copy ra output.
- `AcadEtransmit\` là project riêng (.NET 8, chạy trong AutoCAD), bị loại khỏi project Revit.
- `Installer\` = installer WPF riêng; `release\` = gói cài đặt đã đóng (không tự build lại).

## 3. Cấu trúc mã nguồn

| Thư mục / file | Nội dung |
| --- | --- |
| `App.cs` | Tạo tab Ribbon **MscTools**: panel Coordinates, Rebar, Tracker, Selection, Export |
| `*Command.cs` (gốc) | IExternalCommand cho từng nút Ribbon |
| `Models\` | Dữ liệu / settings (vd. `PlankRebarModel.cs` chứa `PlankRebarConfigItem`, `PlankDrawingSettings`) |
| `Services\` | Logic Revit API |
| `Views\` | Cửa sổ WPF (`.xaml` + code-behind) |
| `Resources\Icons`, `Resources\Families` | Icon ribbon, family nhúng |
| `example\` | Bản vẽ mẫu (vd. `plank rc.pdf`) |

### Các công cụ trên Ribbon
- **Coordinates**: `Command` (Element Coordinate → `CoordinateService`, `CoordinateExtractorWindow`),
  `RelocateCommand` (`RelocateService`), `CogMakerCommand` (trọng tâm khối, đặt detail item – `CogMakerService`).
- **Rebar**:
  - `RebarShapeImageCommand` – vẽ ảnh shape thép, gán `Shape Image` (`RebarShapeImageService`, `RebarImageRenderer`).
  - `PlankRebarCommand` – **Precast Plank Detailing** (xem mục 4, phần đang phát triển chính).
  - `FenderDownstandCommand` – **Precast Fender Downstand** (đang phát triển, xem `docs/ai-memory/fender-downstand-addin.md`).
- **Tracker**: `SyncHistoryCommand` (theo dõi thay đổi khi Sync with Central – `SyncTrackerService`, `SyncLogService`).
- **Selection**: `SmartSelectCommand` (`SmartSelectService`).
- **Export**: `EtransmitExportCommand` – xuất DWG theo sheet rồi eTransmit bằng AutoCAD 2025+ chạy nền, mỗi sheet 1 zip
  (`EtransmitExportService`, `AcadProfileService`, phía AutoCAD là `AcadEtransmit\`). Chi tiết: `docs/ai-memory/dwg-etransmit-addin-spec.md`.

## 4. Precast Plank Detailing (trọng tâm hiện tại)

Luồng: `PlankRebarCommand` → `Views\PlankRebarWindow` (preview 2D tương tác: chuột trái = chọn thép, chuột giữa = pan, không lưới nền)
→ tạo thép → tạo bản vẽ.

| Service | Vai trò |
| --- | --- |
| `PlankGeometryService` | Đọc hình học plank → `PlankGeometryModel` (Origin, LengthDirection, WidthDirection, kích thước) |
| `PlankRebarCreationService` | Tạo Rebar theo cấu hình; ghi Layer/Shape vào Comments (`GetLayerAndShape`: Links→LINKS, Z-Crank→Z-BARS, 2 móc→U-BARS, 1 móc→L-BARS); gán Partition theo Type Mark |
| `PlankDrawingService` | Tạo view: mặt cắt ngang/dọc, **mặt bằng** (`CreatePlanView`: Section nhìn từ trên xuống, BasisZ = −dirH, Up = dirW), dim, gọi tag |
| `PlankRebarTagService` | Tag thép trên mặt cắt (tag chấm BS/non-BS, tag thanh, chu kỳ tag…) |
| `PlankPlanViewService` | Mặt bằng: chọn cây hiện, dim đoạn lòi ra/thụt vào, Multi-Rebar Annotation, tag thanh đơn, tag link |

### Mặt bằng – các quy tắc đã chốt (chi tiết đầy đủ: `docs/ai-memory/plank-drawing-tag-rules.md`)
- 1 mặt bằng; mỗi bộ thép chỉ hiện 1 cây (`SetBarHiddenStatus`), các cây hiện không chồng nhau; bộ > 2 cây không hiện cây đầu/cuối.
  Lớp trên (T) phía trên/phải, lớp dưới (B) phía dưới/trái, cách nhau ≥ 6mm giấy.
- Không dim bê tông. Chỉ dim đoạn thép lòi ra / thụt vào khác cover; không dim lớp trên; đầu có móc → vẽ detail line 1mm tại mép ngoài móc rồi dim.
  Dim thanh đứng đặt phía trong plank; hàng dim tự né thanh hiện + đường gióng.
- Mỗi rebar set 1 **MRA** (type user chọn), đặt ngoài plank: đường đứng bên phải (cách 10mm giấy/đường), đường ngang phía dưới.
  ABR không gộp chung MRA, chỉ đặt 2 đường cạnh nhau. Bộ 1 cây → IndependentTag riêng (setting Plan Single Bar Tag).
- Căn chữ tag MRA: family label căn giữa quanh gốc; bounding box tag con của MRA KHÔNG tin được (dính leader) → chỉ tin mép đối diện leader,
  tâm đứng + tỉ lệ căn chữ lấy trung vị nhóm đường ngang; căn lề trái từng chữ; Revit 2027 dùng leader start Free tại mép chữ.
- Đường gióng (detail line) từ cây hiện tới đường MRA, line style user chọn ("Not applied" = không vẽ).
- **Link**: khung giống nhau = cùng Rebar Number + cùng khoảng rải. 1 khung → MRA có tag. ≥ 2 khung → MRA không tag (chỉ dim)
  + 1 IndependentTag `AddReferences` tất cả khung (family tự đếm host count, vd "5x13B12-4-300 LINKS"), chỉ hiện 1 leader,
  + đường align nối các khung. Tool tự chọn khung / cao độ / phía chữ để né dim-tag đã có.
  Lưu ý: đổi `LeadersPresentationMode` làm Revit reset leader start/end về Attached → phải đặt lại Free sau đó.

### Settings bản vẽ (`PlankDrawingSettings`, combo trên `PlankRebarWindow`)
`PlanViewTemplateName`, `MraTypeName`, `PlanSingleTagTypeName`, `PlanLinkMraTypeName`, `PlanLinkTagTypeName`, `PlanExtLineStyleName`,
cùng các setting mặt cắt (Bar Tag, Link Tag, Dot tag mode, Dimension type…).

### Việc còn tồn đọng
- Đang chờ user test: tag link trên mặt bằng (leader Free sau khi ẩn leader phụ).
- Chưa làm: view 3D của Plank.
- Lỗi đã biết, chưa sửa: `PlankLastRebarSettings` không load lại được (deserialize ElementId); dim B1 thụt vào báo "not parallel" ở mặt cắt có vát.

## 5. Bộ nhớ dự án

`docs/ai-memory/` là bản sao bộ nhớ của Claude Code (spec đã chốt với user, quy tắc làm việc). Bản gốc nằm ở
`%USERPROFILE%\.claude\projects\C--Users-924002-OneDrive---Haskoning-Desktop-Addin-Revit\memory\`.
Khi chốt spec mới với user, cập nhật cả hai nơi (hoặc nhắc user đồng bộ lại).
