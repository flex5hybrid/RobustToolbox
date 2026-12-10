using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using OpenTK.Audio.OpenAL;
using Robust.Client.Audio.Sources;
using Robust.Client.SimulationEnhanced;
using Robust.Shared.Audio.AudioLoading;

namespace Robust.Client.Audio;

// RuCM Simulation Enhanced (sim.audio_async_decode): decoding of large ogg files off the main thread.
//
// Only the Vorbis decoding runs on the worker. Every OpenAL call stays on the main thread, because the OpenAL error
// state checked after each call is shared by all threads. The buffer exists from the start but has no samples; OpenAL
// does not allow filling a buffer that a source already uses, so sources created meanwhile get it only afterwards.
internal sealed partial class AudioManager
{
    /// <summary>Files smaller than this (compressed bytes) are decoded on the spot: short effects take about a ms.</summary>
    private const int AsyncDecodeMinBytes = 64 * 1024;

    private readonly ConcurrentQueue<DecodedAudio> _decodedAudio = new();

    private AudioStream? TryLoadOggAsync(ref Stream stream, string? name)
    {
        if (!_cfg.GetCVar(AudioDecodeCVars.AsyncDecode))
            return null;

        if (!stream.CanSeek)
        {
            var copy = new MemoryStream();
            stream.CopyTo(copy);
            copy.Position = 0;
            stream = copy;
        }

        var length = stream.Length - stream.Position;
        if (length is < AsyncDecodeMinBytes or > int.MaxValue)
            return null;

        var data = new byte[length];
        stream.ReadExactly(data);

        // Same values, and the same exceptions for invalid files, as the full decode gives.
        var info = AudioLoaderOgg.LoadAudioInfo(new MemoryStream(data, writable: false));
        var format = OggFormat(info.Channels);

        var buffer = AL.GenBuffer();
        _checkAlError();

        var handle = new Graphics.ClydeHandle(_audioSampleBuffers.Count);
        var sample = new LoadedAudioSample(buffer) { Waiting = new List<WeakReference<AudioSource>>() };
        _audioSampleBuffers.Add(buffer, sample);

        Task.Run(() =>
        {
            ReadOnlyMemory<short> samples = default;
            Exception? error = null;
            try
            {
                samples = AudioLoaderOgg.LoadAudioData(new MemoryStream(data, writable: false)).Data;
            }
            catch (Exception e)
            {
                error = e;
            }

            _decodedAudio.Enqueue(new DecodedAudio(sample, name, samples, format, (int) info.SampleRate, error));
        });

        var duration = TimeSpan.FromSeconds(info.TotalSamples / (double) info.SampleRate);
        return new AudioStream(this, buffer, handle, duration, (int) info.Channels, name, info.Title, info.Artist);
    }

    private static ALFormat OggFormat(long channels)
    {
        return channels switch
        {
            1 => ALFormat.Mono16,
            2 => ALFormat.Stereo16,
            _ => throw new InvalidOperationException("Unable to load audio with more than 2 channels."),
        };
    }

    /// <summary>Main thread: fills the buffers of finished decodes and starts the sources that wait for them.</summary>
    private void FlushDecodedAudio()
    {
        while (_decodedAudio.TryDequeue(out var decoded))
        {
            var sample = decoded.Sample;

            // Removed (or reloaded) before the decoding finished: the buffer is already deleted.
            if (!_audioSampleBuffers.TryGetValue(sample.BufferHandle, out var current) || current != sample)
            {
                sample.Waiting = null;
                continue;
            }

            if (decoded.Error != null)
            {
                OpenALSawmill.Error($"Failed to decode audio '{decoded.Name}': {decoded.Error}");
            }
            else
            {
                unsafe
                {
                    fixed (short* ptr = decoded.Samples.Span)
                    {
                        AL.BufferData(sample.BufferHandle, decoded.Format, (IntPtr) ptr,
                            decoded.Samples.Length * sizeof(short), decoded.SampleRate);
                    }
                }

                _checkAlError();
            }

            var waiting = sample.Waiting;
            sample.Waiting = null;
            if (waiting == null)
                continue;

            foreach (var reference in waiting)
            {
                if (reference.TryGetTarget(out var source))
                    source.BufferReady(decoded.Error == null ? sample.BufferHandle : 0);
            }
        }
    }

    private sealed record DecodedAudio(
        LoadedAudioSample Sample,
        string? Name,
        ReadOnlyMemory<short> Samples,
        ALFormat Format,
        int SampleRate,
        Exception? Error);
}
