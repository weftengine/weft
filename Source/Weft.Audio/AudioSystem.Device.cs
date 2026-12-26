using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Weft.Core.Logging;
using Weft.Native.OpenAL;
using AL = Weft.Native.OpenAL.OpenAL;

namespace Weft.Audio;

// The device, the context, the render loop of a device that is not real, and the filter.
public sealed unsafe partial class AudioSystem
{
    private const int BlockFrames = 1024;

    private ALCdevice* _device;
    private ALCcontext* _context;
    private bool _offline;
    private int _rate;
    private double _renderCarry;
    private float[] _block = new float[BlockFrames * 2];
    private WavWriter? _wav;
    private int _sends;
    private uint _filter;

    /// <summary>AL_STOP_SOURCES_ON_DISCONNECT_SOFT, of OpenAL Soft's AL_SOFTX_hold_on_disconnect (its headers do not have it yet).</summary>
    private const int StopSourcesOnDisconnect = 0x19AB;

    /// <summary>How often a lost device is looked for, in seconds.</summary>
    private const float ReopenInterval = 1;

    private static int s_defaultChanges;
    private delegate* unmanaged[Cdecl]<ALCdevice*, byte*, int*, byte> _reopen;
    private int _defaultSeen;
    private float _untilReopen;

    // The auxiliary sends of every source: two for the reverb zones' slots, one for the chain of its bus, one for the chain of the master bus.
    internal const int ReverbSends = 2;
    internal const int BusSend = 2;
    internal const int MasterSend = 3;
    private const int SendCount = 4;

    /// <summary>Whether reverb, filters and occlusion work (OpenAL Soft's EFX extension).</summary>
    internal bool HasEfx { get; private set; }

    /// <summary>The auxiliary sends a source has (4 unless the user's OpenAL configuration says less).</summary>
    internal int Sends => _sends;

    /// <summary>The OpenAL filter objects the system has made (one, shared by every voice, once something is filtered).</summary>
    internal int FilterCount => _filter == 0 ? 0 : 1;

    /// <summary>The effect slots the buses' chains hold.</summary>
    internal int ChainSlotCount
    {
        get
        {
            int count = 0;
            foreach (AudioBus bus in _buses.Values)
            {
                count += bus.Chain?.Slots.Length ?? 0;
            }

            return count;
        }
    }

    private bool CanChain(AudioBus bus) => HasEfx && _sends > (bus.IsMaster ? MasterSend : BusSend);

    internal uint ReverbSlotAt(int send) => send < _reverbs.Length ? _reverbs[send].Slot : 0;

    private int[] ContextAttributes()
    {
        var attributes = new List<int>(12);
        if (_offline)
        {
            attributes.AddRange([AL.AlcFormatChannelsSoft, AL.AlcStereoSoft, AL.AlcFormatTypeSoft, AL.AlcFloatSoft]);
        }

        attributes.AddRange([AL.AlcFrequency, _rate, AL.AlcMaxAuxiliarySends, SendCount]);
        if (_hrtf != AudioHrtf.Auto)
        {
            attributes.AddRange([AL.AlcHrtfSoft, _hrtf == AudioHrtf.On ? 1 : 0]);
        }

        attributes.Add(0);
        return [.. attributes];
    }

    private void OpenDevice()
    {
        _rate = _options.SampleRate;
        _offline = _options.Output != AudioOutput.Default;
        ALCdevice* device = _offline ? null : AL.AlcOpenDevice(null);
        if (!_offline && device == null)
        {
            Warn("There is no audio device: sounds are mixed into nowhere.");
            _offline = true;
        }

        if (_offline)
        {
            device = AL.AlcLoopbackOpenDeviceSOFT(null);
            if (device == null)
            {
                Warn("OpenAL could not open its loopback device: audio stays silent.");
                return;
            }
        }

        ALCcontext* context;
        fixed (int* a = ContextAttributes())
        {
            context = AL.AlcCreateContext(device, a);
        }

        if (context == null || AL.AlcMakeContextCurrent(context) == 0)
        {
            Warn("OpenAL could not start a context: audio stays silent.");
            if (context != null)
            {
                AL.AlcDestroyContext(context);
            }

            AL.AlcCloseDevice(device);
            return;
        }

        _device = device;
        _context = context;
        AL.AlDistanceModel(AL.AlInverseDistanceClamped);
        AL.AlDopplerFactor(_options.DopplerScale);
        AL.AlListenerf(AL.AlMetersPerUnit, 1f / Math.Max(_options.DistanceFactor, 1e-6f));
        AL.AlListenerf(AL.AlGain, _masterVolume);
        if (_options.Output == AudioOutput.WavFile && _options.WavPath is { } wavPath)
        {
            _wav = new WavWriter(wavPath, _rate);
        }

        fixed (byte* name = "ALC_SOFT_HRTF\0"u8)
        {
            _hasHrtf = AL.AlcIsExtensionPresent(device, name) != 0;
        }

        SetUpEfx();
        if (!_offline)
        {
            SetUpReopening();
        }

        _ = AL.AlGetError(); // whatever the setup left
    }

    // The library has the functions but does not export them.
    private void SetUpReopening()
    {
        fixed (byte* extension = "ALC_SOFT_reopen_device\0"u8, name = "alcReopenDeviceSOFT\0"u8)
        {
            if (AL.AlcIsExtensionPresent(_device, extension) == 0)
            {
                return;
            }

            _reopen = (delegate* unmanaged[Cdecl]<ALCdevice*, byte*, int*, byte>)AL.AlcGetProcAddress(_device, name);
        }

        // What plays when the device goes stands still and goes on with the next one, or every sound would be over.
        AL.AlDisable(StopSourcesOnDisconnect);
        _defaultSeen = Volatile.Read(ref s_defaultChanges);
        fixed (byte* extension = "ALC_SOFT_system_events\0"u8, callbackName = "alcEventCallbackSOFT\0"u8, controlName = "alcEventControlSOFT\0"u8)
        {
            if (AL.AlcIsExtensionPresent(_device, extension) != 0)
            {
                var setCallback = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, int, ALCdevice*, int, byte*, void*, void>, void*, void>)AL.AlcGetProcAddress(_device, callbackName);
                var control = (delegate* unmanaged[Cdecl]<int, int*, byte, byte>)AL.AlcGetProcAddress(_device, controlName);
                int type = AL.AlcEventTypeDefaultDeviceChangedSoft;
                setCallback(&OnDeviceEvent, null);
                _ = control(1, &type, 1);
            }
        }
    }

    // Called on a thread of OpenAL's: the next update of each system sees it.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDeviceEvent(int type, int deviceType, ALCdevice* device, int length, byte* message, void* user)
    {
        if (type == AL.AlcEventTypeDefaultDeviceChangedSoft && deviceType == AL.AlcPlaybackDeviceSoft)
        {
            DefaultDeviceChanged();
        }
    }

    /// <summary>The user made another device the default one: every system with a device moves to it in its next update.</summary>
    internal static void DefaultDeviceChanged() => Interlocked.Increment(ref s_defaultChanges);

    /// <summary>Whether it plays on a device, and not into nowhere or a file.</summary>
    internal bool HasDevice => IsActive && !_offline;

    /// <summary>How often the system went to another device (or to the same one, when it came back).</summary>
    internal int DeviceChanges { get; private set; }

    private bool IsConnected()
    {
        int connected = 1;
        AL.AlcGetIntegerv(_device, AL.AlcConnected, 1, &connected);
        return connected != 0;
    }

    /// <summary>Moves to the default device when there is another one, or when the one in use is gone (unplugged): the context, and all that plays in it, goes along.</summary>
    private void WatchDevice(float dt)
    {
        if (_reopen == null)
        {
            return;
        }

        bool connected = IsConnected();
        int changes = Volatile.Read(ref s_defaultChanges);
        _untilReopen -= dt;
        if (connected ? changes == _defaultSeen : _untilReopen > 0)
        {
            return;
        }

        _defaultSeen = changes;
        _untilReopen = ReopenInterval;
        fixed (int* a = ContextAttributes())
        {
            // A sound server that is only starting may give a device that fails at once.
            if (_reopen(_device, null, a) != 0 && IsConnected())
            {
                DeviceChanges++;
                Log.Info("Audio", connected ? "The sound moved to the new default device." : "The audio device went away: the sound goes on with the default one.");
            }
            else
            {
                _ = AL.AlcGetError(_device); // there is no device now: looked for again in a while
            }
        }
    }

    private void SetUpEfx()
    {
        bool efx;
        fixed (byte* name = "ALC_EXT_EFX\0"u8)
        {
            efx = AL.AlcIsExtensionPresent(_device, name) != 0;
        }

        if (!efx)
        {
            Log.Warn("Audio", "This OpenAL has no EFX extension: no reverb zones, no effects, no filters and no occlusion.");
            return;
        }

        int sends = 0;
        AL.AlcGetIntegerv(_device, AL.AlcMaxAuxiliarySends, 1, &sends);
        _sends = Math.Min(sends, SendCount);
        HasEfx = true;
        CreateReverbs(Math.Clamp(_sends, 0, ReverbSends));
    }

    /// <summary>Mixes <paramref name="dt"/> seconds of the game into nowhere (or the WAV file), a block at a time with the streams topped up between blocks.</summary>
    private void Render(float dt)
    {
        _renderCarry += (double)dt * _rate;
        int frames = (int)_renderCarry;
        _renderCarry -= frames;
        frames = Math.Min(frames, _rate * 10); // a hitch of minutes is not worth mixing
        while (frames > 0)
        {
            int n = Math.Min(frames, BlockFrames);
            fixed (float* block = _block)
            {
                AL.AlcRenderSamplesSOFT(_device, block, n);
            }

            _wav?.Write(_block.AsSpan(0, n * 2));
            frames -= n;
            PumpStreams();
        }
    }

    /// <summary>
    /// The one filter object, set to these gains, or no filter when they are all 1. OpenAL copies a filter's values when it is put on a source, so one object serves every voice.
    /// </summary>
    internal int Filter(FilterGains gains)
    {
        if (!HasEfx || gains == FilterGains.One)
        {
            return AL.AlFilterNull;
        }

        if (_filter == 0)
        {
            uint filter;
            _ = AL.AlGetError();
            AL.AlGenFilters(1, &filter);
            if (!Ok("make a filter"))
            {
                return AL.AlFilterNull;
            }

            _filter = filter;
        }

        float gain = Math.Clamp(gains.Gain, 0, 1);
        float lf = Math.Clamp(gains.Lf, 0, 1);
        float hf = Math.Clamp(gains.Hf, 0, 1);
        if (lf < 1 && hf < 1)
        {
            AL.AlFilteri(_filter, AL.AlFilterType, AL.AlFilterBandpass);
            AL.AlFilterf(_filter, AL.AlBandpassGain, gain);
            AL.AlFilterf(_filter, AL.AlBandpassGainlf, lf);
            AL.AlFilterf(_filter, AL.AlBandpassGainhf, hf);
        }
        else if (lf < 1)
        {
            AL.AlFilteri(_filter, AL.AlFilterType, AL.AlFilterHighpass);
            AL.AlFilterf(_filter, AL.AlHighpassGain, gain);
            AL.AlFilterf(_filter, AL.AlHighpassGainlf, lf);
        }
        else
        {
            AL.AlFilteri(_filter, AL.AlFilterType, AL.AlFilterLowpass);
            AL.AlFilterf(_filter, AL.AlLowpassGain, gain);
            AL.AlFilterf(_filter, AL.AlLowpassGainhf, hf);
        }

        return (int)_filter;
    }

    private void CloseDevice()
    {
        foreach (ReverbSlot reverb in _reverbs)
        {
            DeleteReverb(reverb);
        }

        _reverbs = [];
        if (_filter != 0)
        {
            uint filter = _filter;
            _filter = 0;
            AL.AlDeleteFilters(1, &filter);
        }

        if (AL.AlcGetCurrentContext() == _context)
        {
            AL.AlcMakeContextCurrent(null);
        }

        AL.AlcDestroyContext(_context);
        AL.AlcCloseDevice(_device);
        _context = null;
        _device = null;
        _wav?.Dispose();
        _wav = null;
    }
}

/// <summary>Writes the mix as a 32-bit float stereo WAV file, whose sizes are filled in when it is closed.</summary>
internal sealed class WavWriter : IDisposable
{
    private readonly FileStream _file;
    private readonly int _rate;
    private long _bytes;

    public WavWriter(string path, int rate)
    {
        _rate = rate;
        _file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        _file.Write(new byte[44]);
    }

    public void Write(ReadOnlySpan<float> interleaved)
    {
        _file.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(interleaved));
        _bytes += interleaved.Length * sizeof(float);
    }

    public void Dispose()
    {
        using var header = new MemoryStream(44);
        using var w = new BinaryWriter(header);
        w.Write("RIFF"u8);
        w.Write((int)(36 + _bytes));
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)3); // IEEE float
        w.Write((short)2);
        w.Write(_rate);
        w.Write(_rate * 2 * sizeof(float));
        w.Write((short)(2 * sizeof(float)));
        w.Write((short)32);
        w.Write("data"u8);
        w.Write((int)_bytes);
        _file.Position = 0;
        _file.Write(header.ToArray());
        _file.Dispose();
    }
}
