using System.Net.WebSockets;
using System.IO;
using System.Threading;
using System.Text;
using System.Text.Json;
namespace Winder.UI.Services;

public class WinderWebSocketClient : IDisposable
{
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _reciveTask;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    public bool isConn => _ws?.State == WebSocketState.Open;
    public event Action<string>? MessageRec;
    public event Action<bool>? ConnChang;
    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                ValueWebSocketReceiveResult result;
                     do
                     {
                        result = await ws.ReceiveAsync(buffer.AsMemory(), ct);
                        if (result.MessageType == WebSocketMessageType.Close)
                            return;
                        ms.Write(buffer, 0, result.Count);

                     }while (!result.EndOfMessage);
                    if (result.MessageType == WebSocketMessageType.Text && ms.Length > 0)
                        MessageRec?.Invoke(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        finally
        {
            if(ReferenceEquals(_ws, ws))
            _ws = null;
            ConnChang?.Invoke(false);
        }
    }
    public async Task<bool> ConnAsync(Uri wsUri, CancellationToken ct = default)
    {
        await DisconnectAsync();
        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        try
        {
            await ws.ConnectAsync(wsUri, ct);
        }
        catch 
        {
            ws.Dispose();
            return false;
        }
        _ws = ws;
        _cts = new CancellationTokenSource();
        ConnChang?.Invoke(true);
        _reciveTask = Task.Run(() => ReceiveLoopAsync(ws, _cts.Token));
        return true;
    }
    public async Task DisconnectAsync()
    {
        var oldWS = _ws;
        var oldCts = _cts;
        var oldTask = _reciveTask;
        _ws = null;
        _cts = null;
        _reciveTask = null;
            if (oldCts is not null)
                oldCts.Cancel();
            if (oldWS is not null && oldWS.State == WebSocketState.Open)
            {
                using var Cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await oldWS.CloseAsync(WebSocketCloseStatus.NormalClosure, "Normal", Cts.Token);
                }
                catch { }
            }   
            if(oldTask is not null)
                try { await oldTask; } catch { }
            oldWS?.Dispose();
            oldCts?.Dispose();

    }
    public async Task<bool> SendTextAsync(string payload, CancellationToken ct = default)
    {
        var ws = _ws;
        bool locked = false;
        if (ws is null || ws.State != WebSocketState.Open)
            return false;
        byte[] buff = Encoding.UTF8.GetBytes(payload);
        try
        {
            await _semaphore.WaitAsync(ct);
            locked = true;
            if(ws.State != WebSocketState.Open) return false;
            await ws.SendAsync(buff.AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        catch { return false; }
        finally { if (locked) _semaphore.Release(); }
        return true;
    }
    public Task<bool> SendJsonAsync(object payload, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(payload);
        return SendTextAsync(json, ct);
    }
    public void Dispose()
    {
        _cts?.Cancel();
        _ws?.Dispose();
        _cts?.Dispose();
        _semaphore?.Dispose();
    }
}
