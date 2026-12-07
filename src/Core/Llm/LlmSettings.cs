namespace WorkflowLogVerifier.Core.Llm;

public enum AuthMode
{
    /// <summary>Gửi cả header "api-key" và "Authorization: Bearer" (an toàn cho hầu hết endpoint Foundry/Azure OpenAI).</summary>
    Both,
    /// <summary>Chỉ header "api-key: ..." (Azure OpenAI / Foundry key).</summary>
    ApiKeyHeader,
    /// <summary>Chỉ header "Authorization: Bearer ..." (OpenAI-compatible, Entra token).</summary>
    Bearer
}

/// <summary>Cấu hình kết nối LLM (Azure AI Foundry hoặc endpoint tương thích OpenAI chat/completions).</summary>
public sealed class LlmSettings : ObservableObject
{
    string _endpoint = "", _model = "", _apiKey = "", _apiVersion = "2024-10-21", _language = "Tiếng Việt";
    AuthMode _auth = AuthMode.Both;
    int _timeout = 180, _maxSteps = 30, _maxOutputTokens;
    double? _temperature;

    /// <summary>URL Foundry. Có thể là URL đầy đủ tới /chat/completions hoặc chỉ URL gốc của resource.</summary>
    public string Endpoint { get => _endpoint; set => Set(ref _endpoint, value); }
    /// <summary>Tên model / deployment.</summary>
    public string Model { get => _model; set => Set(ref _model, value); }
    public string ApiKey { get => _apiKey; set => Set(ref _apiKey, value); }
    public AuthMode Auth { get => _auth; set => Set(ref _auth, value); }
    /// <summary>api-version dùng khi tự ghép URL Azure OpenAI.</summary>
    public string ApiVersion { get => _apiVersion; set => Set(ref _apiVersion, value); }
    public int TimeoutSeconds { get => _timeout; set => Set(ref _timeout, value); }
    /// <summary>Số vòng gọi LLM tối đa cho mỗi lần phân tích / mỗi câu hỏi chat.</summary>
    public int MaxToolSteps { get => _maxSteps; set => Set(ref _maxSteps, value); }
    /// <summary>0 = không gửi (dùng mặc định của model).</summary>
    public int MaxOutputTokens { get => _maxOutputTokens; set => Set(ref _maxOutputTokens, value); }
    /// <summary>Để trống = không gửi (một số model suy luận không nhận temperature).</summary>
    public double? Temperature { get => _temperature; set => Set(ref _temperature, value); }
    public string OutputLanguage { get => _language; set => Set(ref _language, value); }

    public LlmSettings Clone() => (LlmSettings)MemberwiseClone();
}
