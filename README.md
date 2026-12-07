# Workflow Log Verifier

Ứng dụng desktop (WPF, C# / .NET 10) dùng **agent LLM** để kiểm định một workflow có chạy đúng hay không, dựa trên file log CSV.

## Chạy

Cần .NET 10 SDK và Windows.

```powershell
dotnet run --project src/App
```

Thử nhanh bằng dữ liệu mẫu: `samples/sample_log.csv` (2 run: `run-001` đúng, `run-002` có 4 lỗi cố ý) và `samples/sample_workflow.json` (tab ② → "Nhập JSON…").

> Dự án nhắm cố định `net10.0`, cần **.NET 10 SDK** (`winget install Microsoft.DotNet.SDK.10`).
> Đặt thư mục dự án ở đường dẫn ngắn (vd `D:\WorkflowLogVerifier`) — đường dẫn > 260 ký tự làm MSBuild lỗi.

## Quy trình dùng

1. **① Log CSV** — chọn file CSV với các cột `id, workflow_run_id, node_key, event_type, event_payload_json, create_at`
   (tự nhận dấu phân cách `,` `;` TAB, ô có xuống dòng/dấu nháy kép, `create_at` dạng ISO hoặc epoch). Chọn *Run đang xét* ở góc phải trên.
2. **② Mô tả workflow** — mô tả tổng thể + danh sách node theo thứ tự chạy; mỗi node có `node_key` (trùng cột log), ý nghĩa, **input kỳ vọng**, **output kỳ vọng**, event_type kỳ vọng, tiêu chí đạt.
   Nút "Lấy node từ log CSV" tạo sẵn danh sách node_key theo thứ tự xuất hiện.
3. **③ Phân tích** — **duyệt tuần tự log theo thời gian** (mọi node xen kẽ đúng như lúc chạy), mỗi **lô** một lượt LLM. Ở mỗi lượt, agent được cung cấp:
   node của dòng đó + mô tả node (input/output/event_type kỳ vọng), mô tả tổng thể workflow, **kết quả các dòng trước** (tóm tắt run, trạng thái từng node, vấn đề đang mở, các event liền trước, các event trước của cùng node), và các **node liên quan**
   (node liền trước/sau trong workflow hoặc do các bước trước nhận định). Kết quả của dòng (đạt / cảnh báo / lỗi / chưa kết luận, các phép kiểm tra, vấn đề, node liên quan, dữ kiện, **bằng chứng: id + trích dẫn nguyên văn** được đối chiếu với log)
   và **ngữ cảnh tích luỹ** mới được lưu lại để đính vào lượt kế tiếp.
   - **Gộp dòng log liên tiếp cùng node thành một lô (cho nhanh, đỡ tốn):** các dòng *liền nhau theo thời gian* có cùng `node_key` được phân tích chung trong một lượt LLM — ví dụ 2 dòng `start`, rồi 3 dòng `prepare`, rồi 3 dòng `get_ocr_list` = 3 lượt thay vì 8. **Không lọc theo node**: nếu một node xuất hiện lại sau khi node khác chạy xen vào (node lặp) thì đó là lô mới. Một lô cũng bị cắt khi đủ số dòng tối đa (ô *"Gộp tối đa … dòng / lượt"*, mặc định 10, tối đa 50, đặt 1 để quay về từng dòng) hoặc khi tổng payload quá lớn (~30.000 ký tự). Agent nhận xét **riêng từng dòng** trong lô (đạt / cảnh báo / lỗi + 1 câu) và đưa ra phần kết luận chung (phép kiểm tra, vấn đề, bằng chứng…) cho cả lô; cột **Lô** trong timeline cho biết các dòng nào đi chung. Dừng/chạy tiếp luôn ở ranh giới lô.
   - **Chọn node để phân tích:** danh sách node bên trái có ô tick (mặc định chọn hết). Node bỏ tick → mọi dòng log của node đó bị **bỏ qua** (không tốn lượt LLM, không có kết quả; kết luận node = "Bỏ qua"); phạm vi được ghi vào system prompt, vào prompt từng dòng, vào bước tổng kết và vào ngữ cảnh để LLM (và agent chat) biết. Bỏ tick một node đã phân tích sẽ xoá kết quả cũ của node đó khi chạy lại.
   - **Dừng / chạy tiếp:** tiến độ và ngữ cảnh lưu sau mỗi dòng; "▶ Phân tích / tiếp tục" chạy tiếp từ dòng chưa phân tích. "↻ Làm lại từ đầu" xoá và chạy lại. Một dòng LLM không nộp được kết quả → ghi "chưa kết luận" rồi đi tiếp (3 dòng liên tiếp lỗi thì dừng).
   - Xong thì gộp kết quả theo node (không gọi LLM) và có một bước tổng kết toàn workflow (kèm kiểm tra tất định: thiếu node, node lạ, sai thứ tự — không tính node bỏ chọn). Nút "Tổng hợp lại node + tổng kết" làm lại bước này mà không duyệt lại log.
   - Màn hình có 3 tab: *Từng dòng log* (timeline + phân tích chi tiết + payload tô màu), *Kết luận node / workflow*, *Ngữ cảnh tích luỹ*.
   - Lưu ý chi phí: mỗi dòng log được chọn = ít nhất một lượt gọi LLM.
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
