using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;

namespace AiInput.Windows.Speech;

public static class ProgressiveConnectionRetry
{
    public static bool IsTransient(Exception exception)
    {
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
        {
            if (cause is AuthenticationException)
            {
                return false;
            }
        }

        return exception switch
        {
            HttpRequestException { StatusCode: { } status } =>
                status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                (int)status is >= 500 and <= 599,
            HttpRequestException or WebSocketException or SocketException or
                TimeoutException or OperationCanceledException => true,
            _ => false
        };
    }

    public static TimeSpan DelayAfterAttempt(int attempt) =>
        TimeSpan.FromMilliseconds(500 * Math.Pow(2, Math.Clamp(attempt - 1, 0, 3)));

    public static HttpRequestException WebSocketFailure(
        ClientWebSocket socket, WebSocketException exception, string endpoint)
    {
        var status = (int)socket.HttpStatusCode >= 100 ? socket.HttpStatusCode : (HttpStatusCode?)null;
        var statusText = status is null ? string.Empty : $"HTTP {(int)status.Value}，";
        return new HttpRequestException(
            $"连接阿里云实时识别失败（{statusText}网络/WebSocket 握手阶段）：{endpoint}",
            exception, status);
    }

    public static string Describe(Exception exception)
    {
        var messages = new List<string>();
        for (Exception? cause = exception; cause is not null && messages.Count < 4; cause = cause.InnerException)
        {
            if (!messages.Contains(cause.Message))
            {
                messages.Add(cause.Message);
            }
        }

        return string.Join(" → ", messages);
    }
}
