using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DeskMate.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace DeskMate.Core.Services;

/// <summary>
/// OpenAI 兼容协议的 AI 文本润色服务（支持 OpenAI、DeepSeek、硅基流动、通义千问、Ollama 等）。
/// </summary>
public sealed class AiPolishService : IAiPolishService
{
    private static readonly HttpClient SharedClient = new()
    {
        Timeout = TimeSpan.FromSeconds(45),
    };

    private readonly IConfigService _config;
    private readonly ILogger<AiPolishService> _logger;
    private readonly HttpClient _http;

    /// <summary>构造 AI 润色服务。</summary>
    public AiPolishService(IConfigService config, ILogger<AiPolishService> logger, HttpClient? httpClient = null)
    {
        _config = config;
        _logger = logger;
        _http = httpClient ?? SharedClient;
    }

    /// <inheritdoc />
    public bool IsConfigured
    {
        get
        {
            var current = _config.Current;
            if (string.IsNullOrWhiteSpace(current.AiApiBaseUrl) || string.IsNullOrWhiteSpace(current.AiModel))
            {
                return false;
            }

            // 本地服务（如 Ollama / LM Studio）允许不填 API Key，其余远端接口必须有 Key。
            return !string.IsNullOrWhiteSpace(current.AiApiKey) || IsLocalEndpoint(current.AiApiBaseUrl);
        }
    }

    /// <inheritdoc />
    public async Task<AiPolishResult> PolishAsync(string text, AiPolishMode mode = AiPolishMode.Polish, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new AiPolishResult(false, text, "便签内容为空，先写点内容再润色吧。");
        }

        var current = _config.Current;
        var baseUrl = (current.AiApiBaseUrl ?? string.Empty).Trim();
        var apiKey = (current.AiApiKey ?? string.Empty).Trim();
        var model = (current.AiModel ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model))
        {
            return new AiPolishResult(false, text, "请先在「设置 - 通用 - AI 润色」中配置接口地址和模型名称。");
        }

        if (string.IsNullOrWhiteSpace(apiKey) && !IsLocalEndpoint(baseUrl))
        {
            return new AiPolishResult(false, text, "请先在「设置 - 通用 - AI 润色」中填写 API Key。");
        }

        var endpoint = BuildChatCompletionsUrl(baseUrl);
        var payload = new
        {
            model,
            temperature = 0.4,
            messages = new object[]
            {
                new { role = "system", content = GetSystemPrompt(mode) },
                new { role = "user", content = text },
            },
        };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var detail = TryExtractErrorMessage(body) ?? $"HTTP {(int)response.StatusCode}";
                _logger.LogWarning("AI 润色接口返回错误：{Status} {Detail}", (int)response.StatusCode, detail);
                return new AiPolishResult(false, text, $"AI 请求失败：{detail}");
            }

            var content = TryExtractContent(body);
            if (string.IsNullOrWhiteSpace(content))
            {
                return new AiPolishResult(false, text, "AI 未返回有效内容，请检查模型名称与接口格式。");
            }

            return new AiPolishResult(true, content.Trim());
        }
        catch (OperationCanceledException)
        {
            return new AiPolishResult(false, text, "已取消 AI 润色。");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "AI 润色网络请求失败");
            return new AiPolishResult(false, text, $"无法连接 AI 接口：{ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AI 润色出现异常");
            return new AiPolishResult(false, text, $"AI 润色失败：{ex.Message}");
        }
    }

    internal static string BuildChatCompletionsUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return $"{trimmed}/chat/completions";
    }

    internal static bool IsLocalEndpoint(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.IsLoopback
               || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
               || uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase);
    }

    internal static string GetSystemPrompt(AiPolishMode mode) => mode switch
    {
        AiPolishMode.Concise =>
            "你是一个专业的中文写作助手。请精简提炼用户的便签内容，保留所有关键信息，去掉冗余词句，保持原意与语言一致。只输出整理后的正文，不要添加多余解释或引号。",
        AiPolishMode.TodoList =>
            "你是一个高效的效率助手。请将用户的便签内容整理成清晰、可执行的待办事项清单（使用「☐ 」或简洁的列表项），保持原意与语言一致。只输出整理后的清单正文，不要添加多余解释。",
        AiPolishMode.Expand =>
            "你是一个专业的写作助手。请在保持原意的前提下，适度扩写和完善用户的便签内容，使其逻辑更清晰、表达更完整自然。只输出润色后的正文，不要添加多余解释或引号。",
        _ =>
            "你是一个专业的文本润色助手。请对用户的便签内容进行润色：修正错别字和语病，理顺句式，让表达更自然、简洁、有条理，同时严格保留原意与原有语言。只输出润色后的正文，不要添加任何开场白、解释或引号。",
    };

    private static string? TryExtractContent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                return null;
            }

            var first = choices[0];
            if (first.TryGetProperty("message", out var message)
                && message.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.String)
            {
                return content.GetString();
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object
                    && error.TryGetProperty("message", out var msg)
                    && msg.ValueKind == JsonValueKind.String)
                {
                    return msg.GetString();
                }

                if (error.ValueKind == JsonValueKind.String)
                {
                    return error.GetString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return body.Length > 140 ? body[..140] + "…" : body;
    }
}
