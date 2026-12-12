using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Robust.Shared3D;

// The generator uses the same fixed input cycle in real-time and replay modes.
var mode = args[0];
var directory = args[1];
var players = int.Parse(args[2]);
var steps = int.Parse(args[3]);
Directory.CreateDirectory(directory);
var clock = Stopwatch.StartNew();
using var proc = Process.GetCurrentProcess();
if (mode == "replay")
{
    var definition = WorldDefinition3DLoader.Load(File.ReadAllBytes(args[4]));
    var world = new AuthoritativeWorld3D(definition);
    for (var id = 1; id <= players; id++)
        world.AddPlayer(id);
    using var trace = new BinaryWriter(File.Create(Path.Combine(directory, "poses.bin")));
    using var times = File.CreateText(Path.Combine(directory, "steps.csv"));
    times.WriteLine("tick,step_ns,encode_ns,bytes");
    for (var step = 1; step <= steps; step++)
    {
        for (var id = 1; id <= players; id++)
            world.ApplyInput(id, Input(id,step));
        var start = Stopwatch.GetTimestamp();
        world.Step();
        var elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
        var state = world.CreateSnapshot();
        var encode = Stopwatch.GetTimestamp();
        var bytes = Encoding.UTF8.GetByteCount(NetworkProtocol3D.Serialize(state));
        times.WriteLine(FormattableString.Invariant($"{step},{elapsed},{Stopwatch.GetElapsedTime(encode).TotalNanoseconds},{bytes}"));
        foreach (var p in state.Players)
        {
            trace.Write(step);
            trace.Write(p.PlayerId);
            trace.Write(p.PositionX);
            trace.Write(p.PositionY);
            trace.Write(p.PositionZ);
            trace.Write(p.VelocityX);
            trace.Write(p.VelocityY);
            trace.Write(p.VelocityZ);
            trace.Write(p.FacingYaw);
            trace.Write(p.Grounded);
            trace.Write(p.AcknowledgedInput);
        }
    }
    return;
}

var port = int.Parse(args[4]);
var sha = args[5];
var peers = new Peer[players];
using var done = new CancellationTokenSource();
var stop = done.Token;
try
{
    for (var i = 0; i < players; i++)
        peers[i] = await Open(i);
    using var timer = Robust.Shared.Timing.PrecisionSleep.Create();
    var offset = clock.Elapsed.TotalSeconds;
    File.WriteAllText(Path.Combine(directory, "ready.json"),
        JsonSerializer.Serialize(new { offset, timestamp = Stopwatch.GetTimestamp(), frequency = Stopwatch.Frequency }));
    var startCpu = proc.TotalProcessorTime;
    long late = 0;
    using var inputs = new BinaryWriter(File.Create(Path.Combine(directory, "inputs.bin")));
    var closed = new List<object>();
    for (var step = 1; step <= steps; step++)
    {
        var due = offset + (step - 1) / 120d;
        var remaining = due - clock.Elapsed.TotalSeconds;
        if (remaining > 0)
            timer.Sleep(TimeSpan.FromSeconds(remaining));
        if (clock.Elapsed.TotalSeconds - due > 1d / 120)
            late++;
        if (step > 1 && (step - 1) % 7200 == 0 && mode == "churn")
        {
            await peers[0].Close();
            var previous = peers[0];
            closed.Add(new { previous.Id, previous.Sequence, previous.LastAck, previous.Frames, previous.Gaps });
            peers[0] = await Open(0);
        }
        foreach (var p in peers)
        {
            if (p.Receive.IsCompleted)
                await p.Receive;
            var input = Input(p.Id, ++p.Sequence);
            p.Sent[p.Sequence] = Stopwatch.GetTimestamp();
            p.Writer.WriteLine(NetworkProtocol3D.Serialize(input));
            // Little-endian <iiqff? plus sequence: global step, id, timestamp, axes, jump, sequence.
            inputs.Write(step);
            inputs.Write(p.Id);
            inputs.Write(p.Sent[p.Sequence]);
            inputs.Write(input.MovementX);
            inputs.Write(input.MovementY);
            inputs.Write(input.Jump);
            inputs.Write(p.Sequence);
        }
    }
    var drain = Stopwatch.StartNew();
    while (drain.Elapsed < TimeSpan.FromSeconds(3) && peers.Any(p => p.LastAck != p.Sequence))
        await Task.Delay(20);
    var incomplete = peers.Count(p => p.LastAck != p.Sequence);
    Console.WriteLine(JsonSerializer.Serialize(new { steps, players, late, closed, incomplete, drainMs = drain.Elapsed.TotalMilliseconds,
        elapsed = clock.Elapsed.TotalSeconds, cpu = (proc.TotalProcessorTime - startCpu).TotalSeconds,
        sessions = peers.Select(p => new { p.Id, p.Sequence, p.LastAck, p.Frames, p.Gaps }) }));
}
finally
{
    done.Cancel();
    foreach (var p in peers)
        if (p != null)
            await p.Close();
}

async Task<Peer> Open(int slot)
{
    var socket = new TcpClient { NoDelay = true };
    await socket.ConnectAsync(IPAddress.Loopback, slot == 0 && args.Length > 6 ? int.Parse(args[6]) : port);
    var reader = new StreamReader(socket.GetStream());
    var first = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
    var hello = NetworkProtocol3D.Deserialize<HelloMessage3D>(first!)!;
    if (hello.Kind != "hello" || hello.ProtocolVersion != 2 || hello.WorldSha256 != sha ||
        hello.FixedDelta != AuthoritativeWorld3D.FixedDelta)
        throw new InvalidDataException("Incompatible server hello");
    var p = new Peer(socket, hello.PlayerId, steps);
    p.Receive = Receive(p, reader, slot == 0 && mode == "slow");
    return p;
}

async Task Receive(Peer p, StreamReader reader, bool slow)
{
    using var log = File.CreateText(Path.Combine(directory, $"peer-{p.Id}.csv"));
    log.WriteLine("time_us,tick,ack,ack_us,interval_us,bytes");
    var pauseAt = 1d;
    long previous = 0, tick = 0;
    try
    {
        while (!stop.IsCancellationRequested)
        {
            if (slow && clock.Elapsed.TotalSeconds >= pauseAt)
            {
                pauseAt += 30;
                await Task.Delay(2000, stop);
            }
            var line = await reader.ReadLineAsync(stop);
            if (line == null)
                throw new EndOfStreamException();
            var now = Stopwatch.GetTimestamp();
            var frame = NetworkProtocol3D.Deserialize<SnapshotMessage3D>(line)!;
            var me = Array.Find(frame.Players, x => x.PlayerId == p.Id)!;
            int ack = checked((int)me.AcknowledgedInput);
            if (frame.Kind != "snapshot" || ack < p.LastAck || ack > p.Sequence || frame.ServerTick <= tick)
                throw new InvalidDataException("Invalid snapshot order or ACK");
            if (tick != 0 && frame.ServerTick != tick + 6)
                p.Gaps++;
            var latency = ack > p.LastAck ? (int)Stopwatch.GetElapsedTime(p.Sent[ack],now).TotalMicroseconds : -1;
            var interval = previous > 0 ? (int)Stopwatch.GetElapsedTime(previous, now).TotalMicroseconds : -1;
            log.WriteLine($"{clock.ElapsedTicks * 1000000 / Stopwatch.Frequency},{frame.ServerTick},{ack},{latency},{interval},{Encoding.UTF8.GetByteCount(line)}");
            p.Frames++;
            p.LastAck = ack;
            tick = frame.ServerTick;
            previous = now;
        }
    }
    catch (Exception ex) when ((stop.IsCancellationRequested || p.Closing) &&
                                ex is IOException or OperationCanceledException or ObjectDisposedException) { }
}

static InputMessage3D Input(int player, int sequence)
{
    var phase = (sequence - 1 + (player - 1) * 37) % 1200;
    return new InputMessage3D {
        Sequence = (ulong)sequence,
        MovementX = (phase / 240) switch { 1 => 1, 3 => -1, _ => 0 },
        MovementY = (phase / 240) switch { 0 => 1, 2 => -1, _ => 0 },
        Jump = phase is 60 or 660,
    };
}

sealed class Peer(TcpClient socket, int id, int steps)
{
    public readonly int Id = id;
    public volatile int Sequence;
    public volatile int LastAck;
    public volatile bool Closing;
    public int Frames;
    public int Gaps;
    public long[] Sent = new long[steps + 1];
    public readonly StreamWriter Writer = new(socket.GetStream()) { AutoFlush = true };
    public Task Receive = Task.CompletedTask;
    public async Task Close()
    {
        Closing = true;
        socket.Dispose();
        await Receive.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
