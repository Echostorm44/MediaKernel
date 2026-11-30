using MediaKernel.Core.Audio;

namespace MediaKernel.Playback;

/// <summary>
/// What a <see cref="MediaPlayer"/> is opened with. Every value has a default that plays a file
/// correctly; nothing here has to be set.
/// </summary>
public sealed class MediaPlayerOptions
{
    /// <summary>Playback volume, 0 to 1.</summary>
    public float Volume { get; init; } = 1.0f;

    /// <summary>
    /// Decode and show the pictures, but play no sound and open no device.
    /// </summary>
    /// <remarks>
    /// The clock is then driven by the first picture rather than by the sound, which is what a
    /// test harness wants and what a machine with no audio device gets. The audio track is still
    /// decoded and discarded: the channels are bounded, so a track nobody reads stops the decode
    /// loop as soon as it fills.
    /// </remarks>
    public bool Silent { get; init; }

    /// <summary>
    /// The device to play through. Null uses the platform's, which today means WASAPI on
    /// Windows and silence elsewhere.
    /// </summary>
    /// <remarks>
    /// A caller that supplies one keeps it: the player does not dispose a device it did not
    /// open, because a host that mixes several players through one device would lose it on the
    /// first one closed.
    /// </remarks>
    public IAudioOutput? AudioOutput { get; init; }

    /// <summary>
    /// Ask the platform device for exclusive use of the endpoint: no mixing with other
    /// applications, no resampling by the operating system, and the lowest latency the hardware
    /// will do.
    /// </summary>
    /// <remarks>
    /// Only consulted when <see cref="AudioOutput"/> is null, since a supplied device has already
    /// been constructed with whatever mode its owner chose. Windows only today.
    ///
    /// <b>The request can be refused</b>, for ordinary reasons: another application holds the
    /// endpoint, the user has switched exclusive mode off for the device, or the hardware will not
    /// take the file's format natively. The device then falls back to shared and says so through
    /// <c>WasapiAudioOutput.IsExclusive</c> and <c>ExclusiveModeFallbackReason</c>, because
    /// refusing to play would be worse than mixing — and because a mode that is silently never
    /// granted is indistinguishable from one that does not work.
    /// </remarks>
    public bool ExclusiveAudio { get; init; }

    /// <summary>
    /// The file's ReplayGain figures, for volume levelling at playback. Null applies no gain.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Supplied by the caller rather than read here on purpose. A library application already has
    /// these indexed — it scanned them when it catalogued the file — and re-reading the tags on
    /// every play would be work for an answer it already has. It also keeps the policy where the
    /// plan puts it: which of track or album gain to use, the preamp, and what to do about
    /// clipping are the application's decisions, not the engine's.
    /// </para>
    /// <para>
    /// <c>Audio/ReplayGainNormalizer.cs</c> existed for some time with no caller but its own
    /// tests, so no playback path applied a gain at all. This is the hook that changes that.
    /// </para>
    /// </remarks>
    public ReplayGainInfo? ReplayGain { get; init; }

    /// <summary>
    /// Whether to use the track gain, the album gain, or neither. Ignored when
    /// <see cref="ReplayGain"/> is null.
    /// </summary>
    /// <remarks>
    /// Album gain is the one that preserves the relative levels a record was mastered with, so a
    /// quiet track on a loud album stays quiet; track gain makes every track equally loud and
    /// flattens that intent. Neither is correct in general, which is why it is a setting.
    /// </remarks>
    public ReplayGainMode ReplayGainMode { get; init; } = ReplayGainMode.Album;

    /// <summary>
    /// Extra gain in dB applied on top of ReplayGain, FFmpeg's and foobar2000's "preamp".
    /// </summary>
    /// <remarks>
    /// ReplayGain targets a reference level well below full scale, so a correctly levelled
    /// library plays quieter than an unlevelled one and listeners reach for this. Applied by the
    /// normalizer, inside its peak protection, so a preamp cannot be used to clip past the
    /// protection.
    /// </remarks>
    public float ReplayGainPreampDb { get; init; }

    /// <summary>
    /// Whether to hold the gain back when the file's peak says it would clip.
    /// </summary>
    /// <remarks>
    /// On by default. The peak comes from the file's <c>REPLAYGAIN_*_PEAK</c> tags, which were
    /// not even being parsed until the same change that added this: without them the protection
    /// had nothing to protect with.
    /// </remarks>
    public bool ReplayGainPeakProtection { get; init; } = true;

    /// <summary>
    /// How many decoded pictures are held back so they can be shown in timestamp order.
    /// </summary>
    /// <remarks>
    /// A player should not need this: a decoder hands out pictures in the order they are
    /// displayed. It is here because one did not - MPEG-2 through this project's own pipeline
    /// handed out decode order, each I or P picture three slots before its place - and because a
    /// buffer is the only thing that can put that right from outside. Four is one more than the
    /// reordering depth of a stream with two B pictures between references, which is the common
    /// case; raising it costs memory and latency, and lowering it to 1 turns the reordering off.
    /// <para>
    /// It does not hide the fault: <see cref="MediaPlayer.FramesOutOfOrder"/> counts every
    /// picture that arrived out of order, so a host can report it.
    /// </para>
    /// </remarks>
    public int ReorderDepth { get; init; } = 4;
}
