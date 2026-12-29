using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AiInput.Windows.Configuration;

public static partial class SecretResolver
{
    private const string Prefix = "dpapi:";

    [GeneratedRegex(@"^env:[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentReference();

    public static bool IsEnvironment(string value) => EnvironmentReference().IsMatch(value);
    public static bool IsProtected(string value) => value.StartsWith(Prefix, StringComparison.Ordinal);
    public static string Protect(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl))
            throw new InvalidDataException("密钥不能为空，也不能包含控制字符。");
        var bytes = Encoding.UTF8.GetBytes(key.Trim());
        try
        {
            return Prefix + Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static string Resolve(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (IsEnvironment(value)) return Environment.GetEnvironmentVariable(value[4..]) ?? "";
        if (!IsProtected(value)) throw new InvalidDataException("请使用环境变量或在模型编辑器中重新输入密钥。");
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(value[Prefix.Length..]), null,
                DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw new InvalidDataException("当前 Windows 用户无法解密此凭据，请在模型编辑器重新输入密钥。");
        }
    }
}
