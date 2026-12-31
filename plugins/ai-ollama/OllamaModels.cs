namespace Qodalis.Server.Plugin.Ai.Ollama;

/// <summary>What the table knows of a model family.</summary>
public readonly record struct OllamaTableCapabilities(bool Tools, bool Images, bool Reasoning);

/// <summary>
/// The capability table of the Ollama provider, used ONLY for a model whose <c>POST /api/show</c> lists no capabilities (an older server, or <c>show</c> unreadable): <c>show</c> always wins. It is keyed by the
/// whole family name (the part of the model name after the last <c>/</c> and before the <c>:</c>), and says what the model families are documented to do. The rows are those of the Node server (sources, read on
/// 2026-12-30: ollama.com/search?c=tools, ?c=vision and ?c=thinking, and the Ollama documentation for the families its examples name: llama3.1, llama3.2, llama3.3, qwen3, gpt-oss, gemma4). A model in no row is
/// conservative: <c>tools</c> false. The rows <c>gemma4</c> and <c>qwen3.8-flash-next</c> are vision only, as in Node and in the shared vectors (a recorded open item).
/// </summary>
public static class OllamaModels
{
    private static readonly OllamaTableCapabilities T = new(Tools: true, Images: false, Reasoning: false);
    private static readonly OllamaTableCapabilities TR = new(Tools: true, Images: false, Reasoning: true);
    private static readonly OllamaTableCapabilities TIR = new(Tools: true, Images: true, Reasoning: true);
    private static readonly OllamaTableCapabilities I = new(Tools: false, Images: true, Reasoning: false);

    private static readonly Dictionary<string, OllamaTableCapabilities> Families = new(StringComparer.Ordinal)
    {
        // named by the documentation's examples
        ["llama3.1"] = T,
        ["llama3.2"] = T,
        ["llama3.3"] = T,
        ["qwen3"] = TR,
        ["gpt-oss"] = TR,
        ["gemma4"] = I,
        // tools and thinking in the library filters, with vision where the vision filter lists them
        ["bonsai-2"] = TIR,
        ["deepseek-v4.1-flash"] = TIR,
        ["ergo"] = TR,
        ["flint-1.1"] = TR,
        ["glm-5.3"] = TR,
        ["glm-5.3-flash"] = TIR,
        ["glm-5.4"] = TIR,
        ["inkling-2-mini"] = TIR,
        ["lfm3"] = TR,
        ["medgemma2"] = TIR,
        ["mimo-v2.6"] = TIR,
        ["mistral-5-flash"] = TR,
        ["mistral-5-nano"] = TR,
        ["muse-glimmer"] = TIR,
        ["muse-glimmer-1.5"] = TIR,
        ["nemotron-3.5-lightning"] = TR,
        ["ornith-1.5"] = TIR,
        ["qwen3.8"] = TIR,
        ["qwen4"] = TIR,
        ["ripple-preview"] = TR,
        // vision only
        ["molmo3"] = I,
        ["molmoweb2"] = I,
        ["qwen3.8-flash-next"] = I,
    };

    /// <summary>The family name of a model name: no namespace, no tag (<c>hf.co/someone/gpt-oss:20b</c> is <c>gpt-oss</c>).</summary>
    public static string FamilyOf(string modelName)
    {
        var last = modelName[(modelName.LastIndexOf('/') + 1)..];
        var colon = last.IndexOf(':');
        return (colon >= 0 ? last[..colon] : last).ToLowerInvariant();
    }

    /// <summary>What the table says of a model, or null when its family is in no row.</summary>
    public static OllamaTableCapabilities? Table(string modelName) => Families.TryGetValue(FamilyOf(modelName), out var row) ? row : null;
}
