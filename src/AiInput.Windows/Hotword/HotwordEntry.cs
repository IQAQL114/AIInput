using System.Text.Json.Serialization;

namespace AiInput.Windows.Hotword;

/// <summary>
/// 一条热词。文件格式见 <c>hotwords.json</c>，人工可以直接编辑。
/// </summary>
public sealed class HotwordEntry
{
    /// <summary>热词本体，发给 DashScope 的 vocabulary 的 key。</summary>
    public string Term { get; set; } = string.Empty;

    /// <summary>识别权重，1-100。越高越强。</summary>
    public int Weight { get; set; } = 5;

    /// <summary>常见误识别形式，仅供 Agent 参考与离题守卫整词豁免，不发给服务端。</summary>
    public List<string> Aliases { get; set; } = new();

    /// <summary>只在本机显示的备注。</summary>
    public string Note { get; set; } = string.Empty;

    /// <summary>来源：manual（手写）/ agent（自动提炼）。</summary>
    public string Source { get; set; } = "manual";

    /// <summary>Agent 给的置信度 0-1，低于门槛直接丢弃。</summary>
    public double Confidence { get; set; } = 1.0;

    /// <summary>自动生成时间。</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>观察期：连续几次识别里都出现了这个词才转正。</summary>
    public int HitStreak { get; set; }

    /// <summary>是否已转正参与 ASR。false 时只留在文件里等观察。</summary>
    public bool Promoted { get; set; } = true;

    /// <summary>累计命中次数。</summary>
    public int UseCount { get; set; }

    [JsonIgnore]
    public bool IsActive => Promoted;
}

/// <summary>热词文件根结构。</summary>
public sealed class HotwordFile
{
    public int Version { get; set; } = 1;

    /// <summary>可选的领域说明，作为上下文提示给支持热词的 ASR。</summary>
    public string Context { get; set; } = string.Empty;

    public List<HotwordEntry> Words { get; set; } = new();
}
