namespace DeskMate.Core.Interfaces;

/// <summary>AI 润色模式。</summary>
public enum AiPolishMode
{
    /// <summary>润色优化：修正错别字、理顺语句、提升表达清晰度。</summary>
    Polish,

    /// <summary>精简提炼：保留核心要点，去除冗余。</summary>
    Concise,

    /// <summary>整理待办：提炼为清晰的条目/待办清单。</summary>
    TodoList,

    /// <summary>扩写完善：补充细节与条理，使内容更完整。</summary>
    Expand,
}

/// <summary>AI 润色结果。</summary>
public sealed record AiPolishResult(bool Success, string Text, string? ErrorMessage = null);

/// <summary>
/// AI 文本润色服务（兼容 OpenAI Chat Completions 接口协议）。
/// </summary>
public interface IAiPolishService
{
    /// <summary>当前是否已配置可用的 AI 接口。</summary>
    bool IsConfigured { get; }

    /// <summary>调用 AI 对文本进行润色/整理。</summary>
    Task<AiPolishResult> PolishAsync(string text, AiPolishMode mode = AiPolishMode.Polish, CancellationToken cancellationToken = default);
}
