using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;

var process = new DiagnosticsClient(int.Parse(args[0]));
using var session = process.StartEventPipeSession(
    new[] { new EventPipeProvider("Robust.SnapshotDelivery", EventLevel.Informational) },
    requestRundown: false);
using var source = new EventPipeEventSource(session.EventStream);
using var writer = new StreamWriter(args[1]);
writer.WriteLine("time_utc_ticks,event,session,tick,bytes_or_admission,sequence,transport_result");
source.Dynamic.All += ev =>
{
    if (ev.ProviderName != "Robust.SnapshotDelivery")
        return;
    var id = (int) ev.ID;
    var to = id <= 5 || id is 8 or 9 ? ev.PayloadByName("toTick") : null;
    var sequence = id is >= 6 and <= 9 ? ev.PayloadByName("sequence") : null;
    var user = ev.PayloadByName("session");
    var detail = id == 2 ? ev.PayloadByName("payloadBytes") : id == 3 ? ev.PayloadByName("accepted") : null;
    var transport = id == 2 ? ev.PayloadByName("transportResult") : null;
    writer.WriteLine($"{ev.TimeStamp.ToUniversalTime().Ticks},{id},{user},{to},{detail},{sequence},{transport}");
};
// The runner closes the recording while the target still runs so EventPipe can flush its last block.
_ = Task.Run(() =>
{
    if (Console.ReadLine() == "stop")
        session.Stop();
});
source.Process();
writer.Flush();
