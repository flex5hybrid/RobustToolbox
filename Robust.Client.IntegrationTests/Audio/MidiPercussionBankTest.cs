using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client;
using Robust.Client.Audio.Midi;
using Robust.Shared.Audio.Midi;
using Robust.Shared.ContentPack;

namespace Robust.UnitTesting.Client.Audio;

public sealed class MidiPercussionBankTest : RobustIntegrationTest
{
    [Test]
    public async Task FileBankSelectPreservesPercussionChannel()
    {
        var client = StartClient(new ClientIntegrationOptions { Pool = false });
        await client.WaitIdleAsync();
        await client.WaitPost(() => client.Resolve<IBaseClient>().StartSinglePlayer());
        await client.WaitIdleAsync();

        // Soundfont discovery enumerates user files. The in-memory test provider does not implement Find.
        var userData = Directory.CreateTempSubdirectory("robust-midi-");
        try
        {
            await client.WaitAssertion(() =>
            {
                client.Resolve<IResourceManagerInternal>().Initialize(userData.FullName, true);
                var manager = client.Resolve<IMidiManager>();
                var renderer = manager.GetNewRenderer();
                Assert.That(renderer, Is.Not.Null);
                try
                {
                    CheckControllerEvents(renderer!);
                }
                finally
                {
                    renderer!.Dispose();
                    // Dispose queues the native synth for release on the MIDI thread.
                    Assert.That(SpinWait.SpinUntil(() => manager.Renderers.Count == 0, TimeSpan.FromSeconds(10)),
                        Is.True, "Timed out waiting for the MIDI renderer to release its native resources.");
                }
            });
        }
        finally
        {
            userData.Delete(true);
        }
    }

    private static void CheckControllerEvents(IMidiRenderer renderer)
    {
        const byte drums = RobustMidiEvent.PercussionChannel;
        var original = renderer.RendererState.Controllers.AsSpan[drums].AsSpan[0];
        var requested = (byte)((original + 1) % 128);
        var melodic = renderer.RendererState.Controllers.AsSpan[0].AsSpan[0];

        renderer.DisableProgramChangeEvent = true;
        renderer.SendMidiEvent(RobustMidiEvent.BankSelect(0, requested, 0), false);
        Assert.That(renderer.RendererState.Controllers.AsSpan[0].AsSpan[0], Is.EqualTo(melodic));

        renderer.DisableProgramChangeEvent = false;
        renderer.SendMidiEvent(RobustMidiEvent.BankSelect(0, requested, 0), false);
        renderer.SendMidiEvent(RobustMidiEvent.ControlChange(drums, 7, 85, 0), false);
        renderer.SendMidiEvent(RobustMidiEvent.BankSelect(drums, requested, 0), false);

        var state = renderer.RendererState;
        Assert.That(state.Controllers.AsSpan[0].AsSpan[0], Is.EqualTo(requested));
        Assert.That(state.Controllers.AsSpan[drums].AsSpan[7], Is.EqualTo(85));
        Assert.That(state.Controllers.AsSpan[drums].AsSpan[0], Is.EqualTo(original));
        renderer.ApplyState(state);
        Assert.That(renderer.RendererState.Controllers.AsSpan[drums].AsSpan[0], Is.EqualTo(original));
    }
}
