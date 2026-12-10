using System;
using System.Numerics;
using OpenTK.Audio.OpenAL;
using Robust.Shared.Audio;
using Robust.Shared.Maths;
using Robust.Shared.Utility;

namespace Robust.Client.Audio.Sources;

internal sealed class AudioSource : BaseAudioSource
{
    /// <summary>
    /// Underlying stream to the audio.
    /// </summary>
    internal readonly AudioStream SourceStream;

#if DEBUG
    private bool _didPositionWarning;
#endif

    public AudioSource(AudioManager master, int sourceHandle, AudioStream sourceStream) : base(master, sourceHandle)
    {
        SourceStream = sourceStream;
    }

    // RuCM Simulation Enhanced (sim.audio_async_decode): while the samples are being decoded the source has no buffer.
    // What playback was asked to do meanwhile is remembered here; every other parameter is set on the source as usual.
    private bool _waiting;
    private bool _waitingPlay;
    private float _waitingPosition;

    internal void WaitForBuffer()
    {
        _waiting = true;
    }

    /// <summary>The samples are there (or, if <paramref name="buffer"/> is 0, could not be decoded).</summary>
    internal void BufferReady(int buffer)
    {
        if (!_waiting || _isDisposed())
            return;

        _waiting = false;
        if (buffer == 0)
            return;

        AL.Source(SourceHandle, ALSourcei.Buffer, buffer);
        Master._checkAlError();

        if (_waitingPosition > 0f)
            PlaybackPosition = _waitingPosition;

        if (_waitingPlay)
            Playing = true;
    }

    /// <inheritdoc />
    public override bool Playing
    {
        get
        {
            if (!_waiting)
                return base.Playing;

            _checkDisposed();
            return _waitingPlay;
        }
        set
        {
            if (!_waiting)
            {
                base.Playing = value;
                return;
            }

            _checkDisposed();
            _waitingPlay = value;
            if (!value)
                _waitingPosition = 0f; // AL_STOPPED: playing again starts from the beginning.
        }
    }

    /// <inheritdoc />
    public override void Pause()
    {
        if (_waiting)
            _waitingPlay = false;
        else
            base.Pause();
    }

    /// <inheritdoc />
    public override void Restart()
    {
        if (!_waiting)
        {
            base.Restart();
            return;
        }

        _waitingPosition = 0f;
        _waitingPlay = true;
    }

    /// <inheritdoc />
    public override float PlaybackPosition
    {
        get
        {
            if (!_waiting)
                return base.PlaybackPosition;

            _checkDisposed();
            return _waitingPosition;
        }
        set
        {
            if (!_waiting)
            {
                base.PlaybackPosition = value;
                return;
            }

            _checkDisposed();
            _waitingPosition = MathF.Max(value, 0f);
        }
    }

    /// <inheritdoc />
    public override Vector2 Position
    {
        get
        {
            _checkDisposed();
            AL.GetSource(SourceHandle, ALSource3f.Position, out var x, out var y, out _);
            Master._checkAlError();
            return new Vector2(x, y);
        }
        set
        {
            _checkDisposed();

            var (x, y) = value;

            if (!AreFinite(x, y))
            {
                return;
            }
#if DEBUG
            // OpenAL doesn't seem to want to play stereo positionally.
            // Log a warning if people try to.
            if (SourceStream.ChannelCount > 1 && !_didPositionWarning)
            {
                _didPositionWarning = true;
                Master.OpenALSawmill.Warning("Attempting to set position on audio source with multiple audio channels! Stream: '{0}'.  Make sure the audio is MONO, not stereo.",
                    SourceStream.Name);
                // warning isn't enough, people just ignore it :(
                DebugTools.Assert(false, $"Attempting to set position on audio source with multiple audio channels! Stream: '{SourceStream.Name}'. Make sure the audio is MONO, not stereo.");
            }
#endif

            AL.Source(SourceHandle, ALSource3f.Position, x, y, 0);
            Master._checkAlError();
        }
    }

    ~AudioSource()
    {
        Dispose(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            // We can't run this code inside the finalizer thread so tell Clyde to clear it up later.
            Master.DeleteSourceOnMainThread(SourceHandle, FilterHandle);
        }
        else
        {
            if (FilterHandle != 0)
                ALC.EFX.DeleteFilter(FilterHandle);

            AL.DeleteSource(SourceHandle);
            Master.RemoveAudioSource(SourceHandle);
            Master._checkAlError();
        }

        FilterHandle = 0;
        SourceHandle = -1;
    }
}
