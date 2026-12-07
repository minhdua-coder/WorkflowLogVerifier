# Workflow Log Verifier

Ứng dụng desktop (WPF, C# / .NET 10) dùng **agent LLM** để kiểm định một workflow có chạy đúng hay không, dựa trên file log CSV.

## Chạy

Cần .NET 10 SDK và Windows.

```powershell
dotnet run --project src/App
```

Thử nhanh bằng dữ liệu mẫu: `samples/sample_log.csv` (2 run: `run-001` đúng, `run-002` có 4 lỗi cố ý) và `samples/sample_workflow.json` (tab ② → "Nhập JSON…").

> Nếu máy mới có SDK cũ hơn: `dotnet build -p:NetVer=8.0` build tạm cho .NET 8 (mã không dùng API riêng của .NET 10).
> Đặt thư mục dự án ở đường dẫn ngắn (vd `D:\WorkflowLogVerifier`) — đường dẫn > 260 ký tự làm MSBuild lỗi.

## Quy trình dùng

1. **① Log CSV** — chọn file CSV với các cột `id, workflow_run_id, node_key, event_type, event_payload_json, create_at`
   (tự nhận dấu phân cách `,` `;` TAB, ô có xuống dòng/dấu nháy kép, `create_at` dạng ISO hoặc epoch). Chọn *Run đang xét* ở góc phải trên.
2. **② Mô tả workflow** — mô tả tổng thể + danh sách node theo thứ tự chạy; mỗi node có `node_key` (trùng cột log), ý nghĩa, **input kỳ vọng**, **output kỳ vọng**, event_type kỳ vọng, tiêu chí đạt.
   Nút "Lấy node từ log CSV" tạo sẵn danh sách node_key theo thứ tự xuất hiện.
3. **③ Phân tích** — "Phân tích tất cả node + tổng kết". Với mỗi node agent: lọc log theo `node_key` → sắp theo thời gian → đọc `event_payload_json` (có thể phân trang, tìm kiếm, đọc node trước để đối chiếu dữ liệu bàn giao) → nộp kết luận
   (đạt / cảnh báo / lỗi / chưa kết luận) kèm các phép kiểm tra, vấn đề và **bằng chứng: id + node_key + event_type + trích dẫn nguyên văn**.
   Cuối cùng có một bước tổng kết toàn workflow (kèm kiểm tra tất định: thiếu node, node lạ, sai thứ tự).
4. **④ Chat** — hỏi đáp; agent tra cứu kết quả đã lưu trước, đọc lại log gốc khi cần, và phải trích dẫn `[event:<id>]` / `[result:<run>/<node>]`.
5. **⑤ Cấu hình LLM** — URL Foundry, model, API key.

## Chống "bịa" trích dẫn

Agent chỉ đưa `event_id` + `quote`. Ứng dụng **tự tra lại log thật** và đánh dấu từng bằng chứng:

| Dấu | Ý nghĩa |
|---|---|
| ✔ khớp log | id tồn tại trong run và quote nằm nguyên văn trong payload/event_type |
| ✘ quote không có trong log | id đúng nhưng đoạn trích không có |
| ✘ id không tồn tại | agent bịa id |
| ⚠ thuộc run khác | id có nhưng không thuộc run đang phân tích |

`node_key` / `event_type` hiển thị trong bằng chứng luôn lấy từ log thật, không lấy từ lời agent. Trong chat, mỗi trích dẫn cũng được kiểm tra và bấm vào để mở event.

## Cấu hình LLM (Azure AI Foundry)

- **Endpoint URL**: chắc chắn nhất là dán nguyên URL kết thúc bằng `/chat/completions` (kèm `?api-version=…` nếu cần). Hoặc chỉ URL gốc:
  - `https://<tên>.openai.azure.com` → app ghép `/openai/deployments/<model>/chat/completions?api-version=…`
  - `https://<tên>.services.ai.azure.com/openai/v1` → `/chat/completions`
  - URL OpenAI-compatible khác → nối `/chat/completions`
- **Model**: tên deployment/model; **phải hỗ trợ tool (function) calling**.
- **API key**: lưu mã hoá DPAPI (chỉ tài khoản Windows hiện tại giải mã được). Mặc định gửi cả header `api-key` và `Authorization: Bearer`.
- Không gửi `temperature`/`max_tokens` trừ khi bạn nhập (một số model suy luận từ chối các tham số này).

## Dữ liệu lưu ở đâu

- `%LocalAppData%\WorkflowLogVerifier\settings.json` — cấu hình LLM.
- Project (`*.wfv.json`, mặc định `%LocalAppData%\WorkflowLogVerifier\default.wfv.json`) — mô tả workflow, mọi kết quả phân tích, lịch sử chat, đường dẫn file CSV. Tự lưu; dùng "Project mới / Mở / Lưu thành…" để quản lý nhiều bộ.
  CSV không nhúng vào project (chỉ nhớ đường dẫn, tự nạp lại khi mở).

## Cấu trúc

```
src/Core   thư viện: CSV, LogStore, LlmClient, AgentLoop, tool cho agent, AnalysisEngine, ChatEngine, kiểm chứng trích dẫn
src/App    giao diện WPF (MVVM đơn giản)
tests/SelfTest   kiểm thử không cần mạng (LLM giả): dotnet run --project tests/SelfTest
tests/UiSmoke    mở cửa sổ thật, kiểm tra binding, chụp ảnh từng tab
```

## Icon

Icon nằm ở `src/App/Assets/app.ico`; tạo lại bằng `powershell -File tools\make-icon.ps1`.
