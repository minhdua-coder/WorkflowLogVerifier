using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WorkflowLogVerifier.Core.Llm;

public sealed class LlmException : Exception
{
    public LlmException(string message) : base(message) { }
}

public sealed class ToolCall
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Arguments { get; init; } = "{}";
}

public sealed class LlmResponse
{
    public string? Content { get; init; }
    public List<ToolCall> ToolCalls { get; init; } = new();
    public string FinishReason { get; init; } = "";
    public int TotalTokens { get; init; }

    /// <summary>Tin nhắn assistant tối giản để đưa lại vào lịch sử hội thoại.</summary>
    public JsonObject ToAssistantMessage()
    {
        var m = new JsonObject { ["role"] = "assistant", ["content"] = Content };
        if (ToolCalls.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var c in ToolCalls)
                arr.Add(new JsonObject
                {
                    ["id"] = c.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments }
                });
            m["tool_calls"] = arr;
        }
        return m;
    }
}

/// <summary>Client gọi chat/completions (Azure AI Foundry / Azure OpenAI / OpenAI-compatible) có hỗ trợ tool calling.</summary>
public sealed class LlmClient : IDisposable
{
    readonly HttpClient _http;
    readonly LlmSettings _s;

    public LlmClient(LlmSettings settings, HttpMessageHandler? handler = null)
    {
        _s = settings;
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// Ghép URL gọi chat/completions từ giá trị người dùng nhập.
    /// - URL đã kết thúc bằng /chat/completions: dùng nguyên (tự thêm api-version nếu là Azure OpenAI thiếu).
    /// - https://xxx.openai.azure.com: ghép /openai/deployments/{model}/chat/completions?api-version=...
    /// - https://xxx.services.ai.azure.com: dùng /openai/v1 nếu có, nếu không dùng /models/chat/completions.
    /// - Còn lại: nối thêm /chat/completions.
    /// </summary>
    public static string BuildUrl(LlmSettings s)
    {
        var ep = (s.Endpoint ?? "").Trim();
        if (ep.Length == 0) throw new LlmException("Chưa nhập Endpoint URL.");
        if (!Uri.TryCreate(ep, UriKind.Absolute, out var uri))
            throw new LlmException("Endpoint URL không hợp lệ: " + ep);

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.TrimEnd('/');
        var query = uri.Query;
        var origin = uri.GetLeftPart(UriPartial.Authority);
        var ver = string.IsNullOrWhiteSpace(s.ApiVersion) ? "2024-10-21" : s.ApiVersion.Trim();
        var isAzureOpenAi = host.EndsWith(".openai.azure.com") || host.EndsWith(".cognitiveservices.azure.com");
        var isFoundry = host.EndsWith(".services.ai.azure.com");

        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            var needsVersion = (isAzureOpenAi || isFoundry) && !path.Contains("/openai/v1", StringComparison.OrdinalIgnoreCase)
                               && !query.Contains("api-version", StringComparison.OrdinalIgnoreCase);
            return origin + path + (query.Length > 0 ? query : "") +
                   (needsVersion ? (query.Length > 0 ? "&" : "?") + "api-version=" + ver : "");
        }

        if (isAzureOpenAi && !path.Contains("/openai/v1", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(s.Model)) throw new LlmException("Chưa nhập tên model/deployment.");
            return $"{origin}/openai/deployments/{Uri.EscapeDataString(s.Model.Trim())}/chat/completions?api-version={ver}";
        }

        if (isFoundry && !path.Contains("/openai/v1", StringComparison.OrdinalIgnoreCase))
        {
            if (path.StartsWith("/models", StringComparison.OrdinalIgnoreCase))
                return $"{origin}/models/chat/completions?api-version={ver}";
            if (string.IsNullOrWhiteSpace(s.Model)) throw new LlmException("Chưa nhập tên model/deployment.");
            return $"{origin}/openai/deployments/{Uri.EscapeDataString(s.Model.Trim())}/chat/completions?api-version={ver}";
        }

        return origin + path + "/chat/completions" + query;
    }

    public async Task<LlmResponse> CompleteAsync(
        IReadOnlyList<JsonObject> messages,
        IReadOnlyList<AgentTool>? tools,
        string? forceTool,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_s.ApiKey)) throw new LlmException("Chưa nhập API key.");
        var url = BuildUrl(_s);

        var body = new JsonObject
        {
            ["model"] = _s.Model,
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)m.DeepClone()).ToArray())
        };
        if (tools is { Count: > 0 })
        {
            var arr = new JsonArray();
            foreach (var t in tools)
                arr.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["parameters"] = t.Parameters.DeepClone()
                    }
                });
            body["tools"] = arr;
            body["tool_choice"] = forceTool == null
                ? "auto"
                : new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = forceTool } };
        }
        if (_s.MaxOutputTokens > 0) body["max_completion_tokens"] = _s.MaxOutputTokens;
        if (_s.Temperature.HasValue) body["temperature"] = _s.Temperature.Value;

        var payload = body.ToJsonString(JsonUtil.CompactOptions);
        var delay = TimeSpan.FromSeconds(2);
        const int maxAttempts = 5;

        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            if (_s.Auth is AuthMode.Both or AuthMode.ApiKeyHeader) req.Headers.TryAddWithoutValidation("api-key", _s.ApiKey.Trim());
            if (_s.Auth is AuthMode.Both or AuthMode.Bearer)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _s.ApiKey.Trim());

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, _s.TimeoutSeconds)));

            HttpResponseMessage resp;
            string text;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                text = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (attempt >= maxAttempts) throw new LlmException($"Hết thời gian chờ ({_s.TimeoutSeconds}s) khi gọi LLM.");
                await Task.Delay(delay, ct);
                delay *= 2;
                continue;
            }
            catch (HttpRequestException ex)
            {
                if (attempt >= maxAttempts) throw new LlmException("Lỗi kết nối: " + ex.Message);
                await Task.Delay(delay, ct);
                delay *= 2;
                continue;
            }

            using (resp)
            {
                if (resp.IsSuccessStatusCode) return Parse(text);

                var code = (int)resp.StatusCode;
                var retryable = code == 429 || code >= 500;
                if (retryable && attempt < maxAttempts)
                {
                    var wait = delay;
                    if (resp.Headers.RetryAfter?.Delta is { } ra) wait = ra > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : ra;
                    await Task.Delay(wait, ct);
                    delay *= 2;
                    continue;
                }
                throw new LlmException($"HTTP {code} {resp.StatusCode} từ {url}\n{ExtractError(text)}");
            }
        }
    }

    static string ExtractError(string text)
    {
        try
        {
            var n = JsonUtil.ParseLenient(text);
            var msg = n?["error"]?["message"]?.ToString() ?? n?["message"]?.ToString();
            if (!string.IsNullOrWhiteSpace(msg)) return msg!;
        }
        catch { /* không phải JSON */ }
        return JsonUtil.Truncate(text, 1500);
    }

    static LlmResponse Parse(string text)
    {
        JsonNode? root;
        try { root = JsonUtil.ParseLenient(text); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        { throw new LlmException("Phản hồi không phải JSON: " + JsonUtil.Truncate(text, 500)); }

        var choice = root?["choices"]?[0];
        if (choice == null) throw new LlmException("Phản hồi không có 'choices': " + JsonUtil.Truncate(text, 500));
        var msg = choice["message"];
        string? content = null;
        var c = msg?["content"];
        if (c is JsonValue) content = c.ToString();
        else if (c is JsonArray parts)
            content = string.Concat(parts.Select(p => p?["text"]?.ToString() ?? ""));

        var calls = new List<ToolCall>();
        if (msg?["tool_calls"] is JsonArray tcs)
            foreach (var tc in tcs)
            {
                var fn = tc?["function"];
                if (fn == null) continue;
                var args = fn["arguments"]?.ToString();
                calls.Add(new ToolCall
                {
                    Id = tc?["id"]?.ToString() ?? Guid.NewGuid().ToString("N"),
                    Name = fn["name"]?.ToString() ?? "",
                    Arguments = string.IsNullOrWhiteSpace(args) ? "{}" : args!
                });
            }

        return new LlmResponse
        {
            Content = string.IsNullOrEmpty(content) ? null : content,
            ToolCalls = calls,
            FinishReason = choice["finish_reason"]?.ToString() ?? "",
            TotalTokens = root?["usage"]?["total_tokens"]?.GetValue<int>() ?? 0
        };
    }

    /// <summary>Gọi thử một câu đơn giản để kiểm tra cấu hình.</summary>
    public async Task<string> PingAsync(CancellationToken ct)
    {
        var msgs = new List<JsonObject>
        {
            new() { ["role"] = "user", ["content"] = "Trả lời đúng một từ: OK" }
        };
        var r = await CompleteAsync(msgs, null, null, ct);
        return $"{BuildUrl(_s)}\n→ {r.Content ?? "(không có nội dung)"}";
    }
}
