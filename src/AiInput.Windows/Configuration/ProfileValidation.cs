namespace AiInput.Windows.Configuration;

public static class ProfileValidation
{
    public static string Section(string provider) => provider switch
    {
        "online" => "Online",
        "bailian-asr" => "BailianAsr",
        "deepseek-asr" => "DeepSeekAsr",
        "local-asr-server" => "LocalAsrServer",
        "whisper-server" => "WhisperServer",
        "offline-command" => "OfflineCommand",
        _ => throw new InvalidDataException("不支持的识别服务类型。")
    };

    public static void Name(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Length > 120 || value.Any(char.IsControl))
            throw new InvalidDataException("配置名称不能为空、超过 120 字或包含控制字符。");
    }

    public static void Credential(string value)
    {
        if (value == "" || SecretResolver.IsEnvironment(value) || SecretResolver.IsProtected(value)) return;
        throw new InvalidDataException("API 密钥应由编辑器保存，或填写有效的环境变量引用。");
    }

    public static void Url(string value, bool socket = false)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !(uri.Scheme == (socket ? "wss" : "https") || uri.IsLoopback && uri.Scheme == (socket ? "ws" : "http")))
            throw new InvalidDataException(socket
                ? "请填写完整的 wss 地址，不含用户信息、查询串或片段。本机服务可用 ws。"
                : "请填写完整的 HTTPS 地址，不含用户信息、查询串或片段。本机服务可用 HTTP。");
    }

    public static void Speech(SpeechOptions p)
    {
        _ = Section(p.Provider);
        switch (p.Provider)
        {
            case "online":
                Url(p.Online.BaseUrl);
                Model(p.Online.Model);
                Timeout(p.Online.TimeoutSeconds);
                break;
            case "deepseek-asr":
                Url(p.DeepSeekAsr.BaseUrl);
                Timeout(p.DeepSeekAsr.TimeoutSeconds);
                break;
            case "bailian-asr":
                var a = p.BailianAsr;
                Url(a.BaseUrl);
                Model(a.Model);
                Timeout(a.TimeoutSeconds);
                if (!a.StreamingEnabled) break;
                Url(a.RealtimeEndpoint, true);
                Model(a.RealtimeModel);
                if (a.RealtimeProtocol is not ("dashscope-native" or "qwen-realtime"))
                    throw new InvalidDataException("请选择实时识别协议。");
                Timeout(a.RealtimeConnectTimeoutSeconds);
                Timeout(a.RealtimeFinishTimeoutSeconds);
                if (a.RealtimeConnectAttempts is < 1 or > 10) throw new InvalidDataException("连接尝试次数应为 1 到 10。");
                break;
            case "local-asr-server":
                var local = p.LocalAsrServer;
                Host(local.Host, local.Port);
                if (local.AutoStart) ProgramPath(local.ExecutablePath, local.ModelPath);
                Timeout(local.RequestTimeoutSeconds);
                break;
            case "whisper-server":
                var whisper = p.WhisperServer;
                Host(whisper.Host, whisper.Port);
                if (whisper.AutoStart) ProgramPath(whisper.ExecutablePath, whisper.ModelPath);
                Timeout(whisper.RequestTimeoutSeconds);
                break;
            case "offline-command":
                if (string.IsNullOrWhiteSpace(p.OfflineCommand.ExecutablePath))
                    throw new InvalidDataException("请填写本地识别程序路径。");
                Timeout(p.OfflineCommand.TimeoutSeconds);
                break;
        }
    }

    public static void Polish(PolishOptions p)
    {
        if (p.Provider is not ("openai-compatible" or "deepseek")) throw new InvalidDataException("不支持的文字服务类型。");
        Credential(p.ApiKey);
        Url(p.BaseUrl);
        Model(p.Model);
        Timeout(p.TimeoutSeconds);
        if (p.ApiFormat is not ("chat-completions" or "responses"))
            throw new InvalidDataException("请选择 Chat Completions 或 Responses。");
        if (p.MaxCompletionTokens < 0 || !double.IsFinite(p.Temperature) || p.Temperature is < 0 or > 2)
            throw new InvalidDataException("温度应在 0 到 2 之间，输出上限不能为负。");
        if (string.IsNullOrWhiteSpace(p.SystemPrompt)) throw new InvalidDataException("请填写润色提示词。");
    }

    private static void Timeout(int value)
    {
        if (value is < 1 or > 86400) throw new InvalidDataException("请求时限应为 1 到 86400 秒。");
    }

    private static void Model(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            throw new InvalidDataException("请填写模型 ID。");
    }

    private static void Host(string address, int port)
    {
        if (port is < 1 or > 65535 || Uri.CheckHostName(address) == UriHostNameType.Unknown)
            throw new InvalidDataException("请检查服务主机和端口。");
    }

    private static void ProgramPath(string executable, string model)
    {
        if (string.IsNullOrWhiteSpace(executable) || string.IsNullOrWhiteSpace(model))
            throw new InvalidDataException("自动启动需要指定运行程序和模型路径。");
    }
}
