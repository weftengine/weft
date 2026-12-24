using System;
using System.Runtime.InteropServices;
using Weft.Core.Logging;
using Weft.Native.OpenAL;
using Weft.Reflection;
using AL = Weft.Native.OpenAL.OpenAL;

namespace Weft.Audio;

// Head-related transfer functions: OpenAL Soft's binaural rendering for headphones.
public sealed unsafe partial class AudioSystem
{
    private AudioHrtf _hrtf;
    private bool _hasHrtf;

    /// <summary>
    /// Whether OpenAL Soft renders for headphones with head-related transfer functions: <c>auto</c> leaves it to OpenAL Soft (the user's configuration, and whether the device says it is headphones).
    /// The engine setting <c>audio.hrtf</c> sets it. A change takes effect at once; <see cref="HrtfStatus"/> says what came of it.
    /// </summary>
    [Property]
    public AudioHrtf Hrtf
    {
        get => _hrtf;
        set
        {
            if (_hrtf == value)
            {
                return;
            }

            _hrtf = value;
            if (IsActive && _hasHrtf)
            {
                fixed (int* a = ContextAttributes())
                {
                    if (AL.AlcResetDeviceSOFT(_device, a) == 0)
                    {
                        Log.Warn("Audio", "OpenAL could not reset the device to change HRTF.");
                    }
                }
            }
        }
    }

    /// <summary>
    /// What HRTF is doing: <c>enabled</c>, <c>disabled</c>, <c>denied</c>, <c>required</c>, <c>headphones detected</c> (on because of them), <c>unsupported format</c> (the device's output cannot have it), or
    /// <c>unavailable</c> (no OpenAL, or one without the extension).
    /// </summary>
    [Property]
    public string HrtfStatus
    {
        get
        {
            if (!IsActive || !_hasHrtf)
            {
                return "unavailable";
            }

            int status = 0;
            AL.AlcGetIntegerv(_device, AL.AlcHrtfStatusSoft, 1, &status);
            return status switch
            {
                AL.AlcHrtfEnabledSoft => "enabled",
                AL.AlcHrtfDeniedSoft => "denied",
                AL.AlcHrtfRequiredSoft => "required",
                AL.AlcHrtfHeadphonesDetectedSoft => "headphones detected",
                AL.AlcHrtfUnsupportedFormatSoft => "unsupported format",
                _ => "disabled",
            };
        }
    }

    /// <summary>The name of the HRTF data set in use, or an empty string when HRTF is not on.</summary>
    [Property]
    public string HrtfName
    {
        get
        {
            if (!IsActive || !_hasHrtf)
            {
                return "";
            }

            int enabled = 0;
            AL.AlcGetIntegerv(_device, AL.AlcHrtfSoft, 1, &enabled);
            return enabled == 0 ? "" : Marshal.PtrToStringUTF8((nint)AL.AlcGetString(_device, AL.AlcHrtfSpecifierSoft)) ?? "";
        }
    }
}
