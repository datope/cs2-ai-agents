using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace AiTeamHost;

/// <summary>WebSocket-клиент к brain (Python). Всё сетевое — в фоновом потоке, в игру отдаём только готовые планы.</summary>
public sealed class BrainBridge : IDisposable
{
    private readonly string _url;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<string> _outbox = new();
    private readonly SemaphoreSlim _signal = new(0);

    public event Action<Plan, string>? PlanReceived;   // plan, meta-json
    public event Action<bool>? AgentBusyChanged;
    public event Action<string>? Log;
    public event Action<string, List<byte[]>>? VoiceReceived;     // botId, Opus-пакеты

    public bool Connected { get; private set; }

    public BrainBridge(string url) => _url = url;

    public void Start() => _ = Task.Run(RunAsync);

    /// <summary>Снапшоты копятся только последние (важен свежий), приказы/запросы — все.</summary>
    public void Send(string type, object data, bool dropOlderSnapshots = true)
    {
        if (!Connected) return;
        if (dropOlderSnapshots && type == "snapshot" && _outbox.Count > 4) return;
        var payload = JsonSerializer.Serialize(new { type, data }, Json.Opts);
        _outbox.Enqueue(payload);
        _signal.Release();
    }

    private async Task RunAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            try
            {
                await ws.ConnectAsync(new Uri(_url), _cts.Token);
                Connected = true;
                Log?.Invoke($"brain connected: {_url}");
                _outbox.Clear();
                Send("hello", new { client = "AiTeamHost" }, false);

                var rx = ReceiveLoopAsync(ws);
                var tx = SendLoopAsync(ws);
                await Task.WhenAny(rx, tx);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log?.Invoke($"brain connect/io error: {ex.Message}");
            }
            finally
            {
                if (Connected) Log?.Invoke("brain disconnected");
                Connected = false;
            }

            try { await Task.Delay(2000, _cts.Token); } catch { break; }
        }
    }

    private async Task SendLoopAsync(ClientWebSocket ws)
    {
        while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
        {
            await _signal.WaitAsync(_cts.Token);
            while (_outbox.TryDequeue(out var msg))
            {
                var bytes = Encoding.UTF8.GetBytes(msg);
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token);
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws)
    {
        var buf = new byte[64 * 1024];
        var sb = new StringBuilder();
        while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
        {
            sb.Clear();
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buf, _cts.Token);
                if (res.MessageType == WebSocketMessageType.Close) return;
                sb.Append(Encoding.UTF8.GetString(buf, 0, res.Count));
            } while (!res.EndOfMessage);

            try { Handle(sb.ToString()); }
            catch (Exception ex) { Log?.Invoke($"bad brain message: {ex.Message}"); }
        }
    }

    private void Handle(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var type = doc.RootElement.GetProperty("type").GetString();
        switch (type)
        {
            case "plan":
                var plan = doc.RootElement.GetProperty("data").Deserialize<Plan>(Json.Opts)!;
                var meta = doc.RootElement.TryGetProperty("meta", out var m) ? m.GetRawText() : "{}";
                PlanReceived?.Invoke(plan, meta);
                break;
            case "agent_busy":
            {
                var busy = doc.RootElement.GetProperty("data").GetProperty("busy").GetBoolean();
                AgentBusyChanged?.Invoke(busy);
                break;
            }
            case "voice":
            {
                var d = doc.RootElement.GetProperty("data");
                var id = d.GetProperty("id").GetString() ?? "";
                var pk = new List<byte[]>();
                foreach (var e in d.GetProperty("packets").EnumerateArray()) pk.Add(Convert.FromBase64String(e.GetString() ?? ""));
                if (pk.Count > 0) VoiceReceived?.Invoke(id, pk);
                break;
            }
            case "hello":
                Log?.Invoke($"brain hello: {raw}");
                break;
            case "log":
            {
                var d = doc.RootElement.GetProperty("data");
                var text = d.TryGetProperty("text", out var t) ? t.GetString() : raw;
                Log?.Invoke($"[LLM] {text}");
                break;
            }
            case "error":
                Log?.Invoke($"brain error: {raw}");
                break;
            case "noop":
                break;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
