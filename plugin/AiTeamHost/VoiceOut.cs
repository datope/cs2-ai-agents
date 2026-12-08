using BotControllerApi;

namespace AiTeamHost;

public sealed class VoiceUtterance
{
    public string BotId = "";
    public List<byte[]> Packets = new();
    public int Sent;
    public float StartAt = -1f;
    public int Section = 1;
    public int Seq;
}

/// <summary>
/// Голос бота в войс-чате CS2. Каждая реплика (отдельный Opus-поток ffmpeg) получает новый Section,
/// чтобы не склеивать независимые потоки и не ломать декодер клиента; sequence_bytes только растёт.
/// uncompressed_sample_offset не ставится.
/// </summary>
public sealed class VoiceOut
{
    private readonly Dictionary<string, VoiceUtterance> _live = new();
    private readonly Dictionary<string, Queue<VoiceUtterance>> _queued = new();
    private readonly Dictionary<string, int> _seq = new();
    private readonly Dictionary<string, int> _section = new();
    private const int PacketsPerMessage = 2;
    private const float PacketSeconds = 0.010f;
    private const int MaxQueuedPerBot = 4;

    public int Messages, Errors, Dropped, Utterances;
    public int LastRc;
    public string LastError = "";
    public int Humans;
    public string Last = "-";

    public int Pending
    {
        get
        {
            lock (_live)
                return _live.Values.Count(u => u.Sent < u.Packets.Count) + _queued.Values.Sum(q => q.Count);
        }
    }

    private VoiceUtterance StartUtteranceLocked(VoiceUtterance u)
    {
        _seq.TryGetValue(u.BotId, out var seq);
        var sec = _section.TryGetValue(u.BotId, out var prev) ? prev + 1 : 1;
        _section[u.BotId] = sec;
        Utterances++;
        return new VoiceUtterance { BotId = u.BotId, Packets = u.Packets, Section = sec, Seq = seq };
    }

    public void Enqueue(VoiceUtterance u)
    {
        lock (_live)
        {
            if (!_live.TryGetValue(u.BotId, out var cur) || cur.Sent >= cur.Packets.Count)
            {
                _live[u.BotId] = StartUtteranceLocked(u);
            }
            else
            {
                if (!_queued.TryGetValue(u.BotId, out var q))
                    _queued[u.BotId] = q = new Queue<VoiceUtterance>();
                if (q.Count >= MaxQueuedPerBot)
                {
                    q.Dequeue();
                    Dropped++;
                }
                q.Enqueue(u);
            }
            Last = u.BotId;
        }
    }

    public void Clear()
    {
        lock (_live)
        {
            _live.Clear();
            _queued.Clear();
        }
    }

    public void Pump(float now, IBotControllerApi bc, Func<string, (int slot, ulong xuid)?> slotOf, IReadOnlyList<int> humanSlots)
    {
        Humans = humanSlots.Count;
        if (humanSlots.Count == 0) return;

        List<string> bots;
        lock (_live) { bots = _live.Keys.ToList(); }
        foreach (var id in bots)
        {
            VoiceUtterance cur;
            lock (_live)
            {
                if (!_live.TryGetValue(id, out cur!)) continue;
                if (cur.Sent >= cur.Packets.Count)
                {
                    if (_queued.TryGetValue(id, out var q) && q.Count > 0)
                        _live[id] = cur = StartUtteranceLocked(q.Dequeue());
                    else
                        continue;
                }
            }

            var sender = slotOf(cur.BotId);
            if (sender is null) continue;
            var (slot, xuid) = sender.Value;
            if (cur.StartAt < 0f) cur.StartAt = now;

            var behind = (now - cur.StartAt) - cur.Sent * PacketSeconds;
            if (behind > 0.25f) cur.StartAt = now - cur.Sent * PacketSeconds;
            var due = (int)((now - cur.StartAt) / PacketSeconds) + PacketsPerMessage;
            due = Math.Min(due, cur.Sent + PacketsPerMessage);
            while (cur.Sent < cur.Packets.Count && cur.Sent < due)
            {
                var n = Math.Min(PacketsPerMessage, Math.Min(cur.Packets.Count - cur.Sent, due - cur.Sent));
                var total = 0;
                for (var i = 0; i < n; i++) total += cur.Packets[cur.Sent + i].Length;
                var audio = new byte[total];
                var offsets = new uint[n];
                var pos = 0;
                for (var i = 0; i < n; i++)
                {
                    var p = cur.Packets[cur.Sent + i];
                    Buffer.BlockCopy(p, 0, audio, pos, p.Length);
                    pos += p.Length;
                    offsets[i] = (uint)pos;
                }

                var delivered = false;
                foreach (var rec in humanSlots)
                {
                    var rc = bc.SendVoiceFrame(rec, slot, xuid, audio, audio.Length, 48000, 0f, cur.Seq, cur.Section, -1, (uint)n, offsets, offsets.Length, -1, -1);
                    LastRc = rc;
                    if (rc != 0) { Errors++; LastError = $"rc={rc} recipient={rec} sender={slot}"; }
                    else { Messages++; delivered = true; }
                }
                if (!delivered) break;
                cur.Seq += audio.Length;
                _seq[id] = cur.Seq;
                cur.Sent += n;
            }
        }
    }
}
