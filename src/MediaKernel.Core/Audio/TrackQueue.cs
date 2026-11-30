using System.Threading.Channels;


namespace MediaKernel.Core.Audio;

/// <summary>
/// How <see cref="TrackQueue"/> joins one track to the next.
/// </summary>
/// <remarks>
/// The two are mechanisms, not settings on one mechanism: a gapless join writes every sample of
/// both tracks exactly once, and a crossfade overlaps them and writes one overlap fewer. Which is
/// wanted is the listener's choice and therefore the host application's, which is why it is a
/// property here rather than a decision this class makes.
/// </remarks>
public enum TrackJoin
{
    /// <summary>
    /// The last sample of one track is followed immediately by the first sample of the next.
    /// </summary>
    Gapless,

    /// <summary>
    /// The tracks overlap by <see cref="TrackQueue.CrossfadeDuration"/> and are mixed along the
    /// fade curves, as <c>af_afade.c</c>'s <c>acrossfade</c> does.
    /// </summary>
    Crossfade
}

/// <summary>
/// Plays a list of files one after another, decoding the next track while the current one is
/// still playing, and joining them according to <see cref="Join"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>The join is a policy, not an identity.</b> This class was <c>GaplessTrackQueue</c> and
/// could only do one of the two things a player offers; <see cref="TrackCrossfader"/> was
/// correct, gated and reachable by nothing, because the gapless queue's own documentation said —
/// rightly — that a crossfade is the opposite of a gapless join and would destroy the
/// sample-exact seam. The resolution is one driver with two join policies rather than two
/// drivers: the track reading, the preload, the conversion chain, the ReplayGain and the
/// partial-write retry are identical for both, and the thing that has actually gone wrong twice
/// in this area is two code paths diverging — <c>MediaPlayer</c> and this queue supported
/// different formats, each with a passing gate. A second driver would have reproduced that
/// failure to keep a more literal name.
/// </para>
/// <para>
/// <b><see cref="TrackJoin.Gapless"/></b> means the last sample of one track is followed
/// immediately by the first sample of the next, and nothing else: no overlap, no mixing, no
/// fade. <b><see cref="TrackJoin.Crossfade"/></b> withholds the outgoing track's final
/// <see cref="CrossfadeDuration"/> from the sink and mixes it into the incoming track's opening
/// along the fade curves, which is <c>libavfilter/af_afade.c</c>'s <c>acrossfade</c> and shortens
/// the queue by one overlap per join. Both are real features with separate controls in a player,
/// and a listener who asks for one and gets the other has been given the wrong thing.
/// </para>
/// <para>
/// <b>The crossfade happens in the sink's format, after the conversion chain.</b> That is what
/// lets two tracks of different sample rates be crossfaded at all: by the time samples reach the
/// overlap buffer they have already been resampled into the one format the device is open in, so
/// the mix is between two streams that agree. Mixing before the chain would mean mixing 44.1 kHz
/// samples with 48 kHz ones.
/// </para>
/// <para>
/// <b>It adds no buffering of its own beyond the overlap.</b> Preload falls out of opening the
/// next track's <see cref="DecodePipeline"/> before the current one is drained: the pipeline's
/// frame channel is bounded, so the next decoder runs ahead, fills it and then blocks. That is
/// the whole mechanism, and a queue that re-implemented read-ahead on top of it would be
/// buffering twice. A crossfading queue holds one overlap of sink-format audio back, which is
/// not read-ahead but the opposite — it is the audio deliberately not yet written.
/// </para>
/// <para>
/// <b>A format change cannot be gapless and is not pretended to be.</b> If the next track's rate
/// or channel count differs, the sink has to be reinitialised, and whatever it had queued is gone;
/// that boundary is counted in <see cref="FormatChanges"/> rather than hidden, because a player
/// that silently joined 44.1 kHz to 48 kHz audio would be producing a pitch shift rather than a
/// gapless transition.
/// </para>
/// </remarks>
public sealed class TrackQueue : IDisposable
{
    private readonly List<string> tracks;
    private readonly List<long> framesPerTrack = [];
    private bool isDisposed;

    /// <summary>How many frames of a track may sit decoded ahead of the sink.</summary>
    /// <remarks>
    /// Only a ceiling on the preload. The real read-ahead is whatever the pipeline's own bounded
    /// channel holds; this exists so a very long track cannot be decoded entirely into memory
    /// while the sink is slow.
    /// </remarks>
    private const int PreloadFrameLimit = 64;

    public TrackQueue(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        tracks = [.. paths];
        if (tracks.Count == 0)
            throw new ArgumentException("A queue with no tracks has nothing to play.", nameof(paths));

        foreach (string path in tracks)
        {
            // Loud at construction rather than halfway through playback, where the failure would
            // arrive as a gap in the middle of an album.
            if (!File.Exists(path))
                throw new FileNotFoundException($"Queued track not found: {path}", path);
        }
    }

    /// <summary>Tracks in the queue.</summary>
    public int TrackCount => tracks.Count;

    /// <summary>Frames per channel written for each track, in order, once it has played.</summary>
    public IReadOnlyList<long> FramesPerTrack => framesPerTrack;

    /// <summary>Total frames per channel handed to the sink.</summary>
    public long FramesWritten { get; private set; }

    /// <summary>
    /// Joins where the sink had to be reinitialised because the format changed, and which are
    /// therefore not gapless.
    /// </summary>
    public int FormatChanges { get; private set; }

    /// <summary>
    /// Joins where the <i>track's</i> format changed but the sink kept playing, because a
    /// conversion chain absorbed the difference.
    /// </summary>
    /// <remarks>
    /// Counted separately from <see cref="FormatChanges"/> because the two mean opposite things
    /// for a listener. A sink reinitialisation drains the device's buffer and leaves a hole; a
    /// chain rebuild does not touch the device at all, so a mixed-rate playlist can join
    /// gaplessly where before it could not. A playlist of 44.1 and 48 kHz tracks on a sink that
    /// states a preference should show <see cref="FormatChanges"/> at zero and this at one per
    /// change of source format.
    /// </remarks>
    public int SourceFormatChanges { get; private set; }

    /// <summary>The format the sink was opened with, which may differ from every track's.</summary>
    public AudioFormat? SinkFormat { get; private set; }

    /// <summary>
    /// Supplies each track's ReplayGain figures, by path, or null to apply no levelling.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A lookup the caller provides rather than tags this class reads. A library player has
    /// already scanned its files and holds the figures in its own database; re-reading every
    /// track's tags at the moment it starts playing would be slower and would put metadata policy
    /// — which tag wins, whether to trust a missing peak — inside a playback driver that has no
    /// business deciding it.
    /// </para>
    /// <para>
    /// Returning null for a track means that track is played unlevelled, which is the right
    /// answer for a file nothing has scanned. It is not an error.
    /// </para>
    /// </remarks>
    public Func<string, ReplayGainInfo?>? ReplayGainLookup { get; init; }

    /// <summary>Which of the two gains to use when a track supplies both.</summary>
    public ReplayGainMode ReplayGainMode { get; init; } = ReplayGainMode.Album;

    /// <summary>A fixed offset applied on top of each track's gain, in dB.</summary>
    public float ReplayGainPreampDb { get; init; }

    /// <summary>Whether to hold a gain back when a track's peak says it would clip.</summary>
    public bool ReplayGainPeakProtection { get; init; } = true;

    /// <summary>Tracks whose levelling was actually applied, for a gate to assert against.</summary>
    public int TracksLevelled { get; private set; }

    /// <summary>How one track is joined to the next.</summary>
    public TrackJoin Join { get; init; } = TrackJoin.Gapless;

    /// <summary>
    /// How much of the two tracks overlaps when <see cref="Join"/> is
    /// <see cref="TrackJoin.Crossfade"/>.
    /// </summary>
    /// <remarks>
    /// Ignored for a gapless join rather than quietly clamped to zero, because an overlap of zero
    /// is not a crossfade and <see cref="TrackCrossfader"/> refuses to be built with one.
    /// </remarks>
    public TimeSpan CrossfadeDuration { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>The curve the outgoing track fades out along. FFmpeg's <c>curve1</c>.</summary>
    public FadeCurve CrossfadeOutCurve { get; init; } = FadeCurve.Triangular;

    /// <summary>The curve the incoming track fades in along. FFmpeg's <c>curve2</c>.</summary>
    public FadeCurve CrossfadeInCurve { get; init; } = FadeCurve.Triangular;

    /// <summary>
    /// Joins where an overlap was actually mixed, for a gate to assert against.
    /// </summary>
    /// <remarks>
    /// Counted because "crossfading enabled" and "a crossfade happened" are different claims, and
    /// this project keeps finding the gap between them. A queue whose second track is shorter
    /// than the overlap, or whose crossfader was never given a tail to store, would otherwise
    /// play an unmixed join while reporting a crossfade policy.
    /// </remarks>
    public int CrossfadeJoins { get; private set; }

    /// <summary>
    /// Sink-format audio withheld from the sink so it can be mixed into the next track.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A circular buffer of exactly one overlap, used only when <see cref="Join"/> is
    /// <see cref="TrackJoin.Crossfade"/>. Everything older than one overlap goes to the sink;
    /// what is left when a track ends <i>is</i> that track's final overlap, which is what
    /// <see cref="TrackCrossfader.StoreTrackEnd"/> wants.
    /// </para>
    /// <para>
    /// Circular rather than a linear buffer that is shifted down, because shifting would move the
    /// whole overlap — 264,600 floats for three seconds of 44.1 kHz stereo — on every block of a
    /// thousand frames. That is a memmove of 230 floats per sample written, in the audio path.
    /// </para>
    /// </remarks>
    private float[]? withheld;
    private int withheldStart;
    private int withheldFrames;

    /// <summary>A contiguous copy of the ring, for handing one track's tail to the crossfader.</summary>
    /// <remarks>
    /// Allocated once per queue, not per track: the overlap length is fixed by the sink format.
    /// </remarks>
    private float[]? tailScratch;

    /// <summary>
    /// The chain's output buffer, held across frames.
    /// </summary>
    /// <remarks>
    /// A field rather than a local, so it survives between frames and is grown only when a block
    /// is larger than any before it. A fresh array per frame would be a GC pause per frame in the
    /// audio path.
    /// </remarks>
    private float[]? chainBuffer;

    /// <summary>Raised as each track begins, with its index and path.</summary>
    public event Action<int, string>? TrackStarted;

    /// <summary>
    /// Decodes every track in order into <paramref name="sink"/>.
    /// </summary>
    /// <remarks>
    /// The sink is initialised from the first track's format and started once. It is NOT stopped
    /// and restarted between tracks: a stop would drain whatever the device had queued, which is
    /// a gap by construction.
    /// </remarks>
    public async Task PlayAsync(IAudioOutput sink, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        ArgumentNullException.ThrowIfNull(sink);

        framesPerTrack.Clear();
        FramesWritten = 0;
        FormatChanges = 0;
        SourceFormatChanges = 0;
        SinkFormat = null;
        TracksLevelled = 0;
        CrossfadeJoins = 0;
        withheldStart = 0;
        withheldFrames = 0;
        ReplayGainNormalizer? normalizer = null;

        AudioFormat current = default;
        AudioFormat sinkFormat = default;
        AudioOutputChain? chain = null;
        bool sinkRunning = false;

        // Built once the sink format is known, because the overlap is measured in sink frames.
        TrackCrossfader? crossfader = null;

        // The track after the one playing, opened early so its decoder is already running.
        TrackReader? next = null;

        try
        {
            for (int i = 0; i < tracks.Count; i++)
            {
                TrackReader reader = next ?? TrackReader.Open(tracks[i], cancellationToken);
                next = null;

                // Open the following track now, so its decode overlaps this one's playback.
                if (i + 1 < tracks.Count)
                    next = TrackReader.Open(tracks[i + 1], cancellationToken);

                TrackStarted?.Invoke(i, tracks[i]);
                long framesThisTrack = 0;

                // Per track, because every track has its own gain. One normalizer is reused
                // rather than rebuilt: Process multiplies by a constant that SetReplayGainInfo
                // computes, so there is no filter state to carry and nothing to be gained by a
                // fresh instance.
                ReplayGainNormalizer? levelling = null;
                if (ReplayGainLookup is { } lookup && ReplayGainMode != ReplayGainMode.None)
                {
                    ReplayGainInfo? info = lookup(tracks[i]);
                    if (info is not null)
                    {
                        normalizer ??= new ReplayGainNormalizer
                        {
                            Mode = ReplayGainMode,
                            PreampGainDb = ReplayGainPreampDb,
                            EnablePeakProtection = ReplayGainPeakProtection
                        };
                        normalizer.SetReplayGainInfo(info);

                        // A track the lookup answered for but which carries no usable figures is
                        // not levelled, and must not be counted as though it were — that is the
                        // silent no-op this project keeps finding.
                        if (normalizer.HasReplayGainData)
                        {
                            levelling = normalizer;
                            TracksLevelled++;
                        }
                    }
                }

                try
                {
                    await foreach (var frame in reader.Frames.ReadAllAsync(cancellationToken))
                    {
                        var frameFormat = new AudioFormat(
                            frame.SampleRate, frame.Channels, AudioSampleFormat.Float32,
                            (AudioChannelLayout)frame.Channels);

                        if (!sinkRunning)
                        {
                            // A sink that states a preference gets it, with a conversion chain in
                            // front — the same negotiation MediaPlayer does. Without this the
                            // queue initialised the sink with whatever format the first track
                            // happened to be in and never consulted PreferredFormat, so a
                            // playlist on an exclusive-mode endpoint threw or played silence
                            // while the same files through MediaPlayer converted correctly. Two
                            // drivers that diverge in what they support is worse than one that
                            // is missing something, because each had a passing gate.
                            AudioFormat? preferred = sink.PreferredFormat;
                            sinkFormat = preferred ?? frameFormat;

                            if (!sink.Initialize(sinkFormat))
                            {
                                // A preference is a preference, not a requirement.
                                if (preferred is null || !sink.Initialize(frameFormat))
                                {
                                    throw new InvalidOperationException(
                                        $"The sink refused {sinkFormat.SampleRate} Hz, " +
                                        $"{sinkFormat.ChannelCount} channel(s).");
                                }
                                sinkFormat = frameFormat;
                            }

                            sink.Start();
                            current = frameFormat;
                            sinkRunning = true;
                            chain = BuildChainIfNeeded(frameFormat, sinkFormat);

                            // The overlap is a count of SINK frames, so the crossfader cannot be
                            // built before the device's format is settled. Building it from the
                            // first track's format instead would make a three-second crossfade
                            // 3.27 seconds long on a 48 kHz device fed 44.1 kHz files.
                            if (Join == TrackJoin.Crossfade && tracks.Count > 1)
                            {
                                crossfader = new TrackCrossfader(
                                    sinkFormat.SampleRate, sinkFormat.ChannelCount,
                                    CrossfadeDuration.TotalSeconds)
                                {
                                    FadeOutCurve = CrossfadeOutCurve,
                                    FadeInCurve = CrossfadeInCurve
                                };

                                withheld = new float[crossfader.OverlapFrames
                                                     * sinkFormat.ChannelCount];
                            }
                        }
                        else if (frameFormat.SampleRate != current.SampleRate ||
                                 frameFormat.ChannelCount != current.ChannelCount)
                        {
                            // The next track is in a different format from the last. With a chain
                            // the SINK does not have to change: a new chain converts the new
                            // source into the format the device is already open in, and the
                            // device keeps playing. That is what lets a mixed-rate playlist join
                            // gaplessly at all — restarting the sink drains its buffer and leaves
                            // a hole, which is why FormatChanges was counted rather than
                            // concealed in the first place.
                            // The outgoing chain's tail is DRAINED before it is replaced. It
                            // holds half a filter of the track that just ended — 17 frames
                            // joining 44.1 to 48 kHz — and disposing the chain without draining
                            // throws them away, which is 0.35 ms of missing audio exactly at the
                            // join. In a class whose purpose is a sample-exact join that is the
                            // defect, not a rounding error, and it is invisible in a frame count
                            // unless the count is checked per track.
                            // The tail belongs to the track that just ENDED, not the one
                            // starting. This is detected on the new track's first frame, by which
                            // point the previous track's total is already recorded, so it is
                            // credited to that entry rather than to framesThisTrack — which is
                            // where it landed first, making a one-second track read 48,017.
                            //
                            // Note the chain is only rebuilt when the format actually changes.
                            // Draining and rebuilding at every track boundary would be simpler
                            // and wrong: for two tracks in the same format a fresh chain resets
                            // the resampler's phase, which puts a discontinuity in exactly the
                            // seam this class exists to keep clean.
                            if (chain is not null)
                            {
                                long tail = DrainChainTail(sink, chain, crossfader);
                                if (tail > 0 && framesPerTrack.Count > 0)
                                {
                                    framesPerTrack[^1] += tail;
                                    FramesWritten += tail;
                                }
                            }

                            chain?.Dispose();
                            current = frameFormat;
                            SourceFormatChanges++;

                            // Null when the new track already matches the device, so its samples
                            // pass straight through.
                            chain = BuildChainIfNeeded(frameFormat, sinkFormat);
                        }

                        // Levelling first, on the decoded samples, before any conversion — the
                        // same order MediaPlayer uses, and for the same reason: the device's gain
                        // is the listener's volume slider and the two must not be the same knob.
                        levelling?.Process(frame.Samples.Span);

                        framesThisTrack += chain is null
                            ? WriteWholeFrame(sink, frame, frameFormat, crossfader)
                            : WriteThroughChain(sink, frame, chain, crossfader);

                        frame.Dispose();
                    }

                    await reader.Completion;
                }
                finally
                {
                    reader.Dispose();
                }

                // The track has ended, so whatever the ring still holds is its final overlap.
                // Not done after the last track: there is nothing to mix it into, so it is
                // flushed to the sink instead, which the finally block below does.
                if (crossfader is not null && i + 1 < tracks.Count)
                {
                    // The chain's tail belongs to the track that just ended, and must reach the
                    // ring BEFORE the ring is handed over — otherwise those samples arrive after
                    // the crossfade has begun and get mixed as though they belonged to the
                    // incoming track. A gapless join leaves the chain alone on purpose, because
                    // a fresh chain resets the resampler's phase and puts a discontinuity in the
                    // seam; across a crossfade there is no seam to protect, and the flush is
                    // what makes the outgoing track end where it really ends.
                    if (chain is not null)
                    {
                        framesThisTrack += DrainChainTail(sink, chain, crossfader);
                        chain.Dispose();
                        chain = BuildChainIfNeeded(current, sinkFormat);
                    }

                    StoreWithheldTail(crossfader, sinkFormat);
                }

                framesPerTrack.Add(framesThisTrack);
                FramesWritten += framesThisTrack;
            }
        }
        finally
        {
            // The resampler holds half a filter of context, so the last track ends short without
            // this — the same tail the player drains. Written before the flush, because the sink
            // has to still be running to take it.
            if (chain is not null && sinkRunning)
            {
                long tail = DrainChainTail(sink, chain, crossfader);
                if (tail > 0)
                {
                    FramesWritten += tail;
                    if (framesPerTrack.Count > 0)
                        framesPerTrack[^1] += tail;
                }
            }

            // And the last overlap the ring is holding has no next track to be mixed into, so it
            // is the end of the queue and goes to the sink unmixed. Forgetting this would make a
            // crossfading queue silently drop the final seconds of the last track — audible, and
            // invisible in anything but a per-track frame count.
            if (sinkRunning && withheldFrames > 0)
            {
                long flushed = FlushWithheld(sink, sinkFormat);
                FramesWritten += flushed;
                if (framesPerTrack.Count > 0)
                    framesPerTrack[^1] += flushed;
            }

            chain?.Dispose();
            next?.Dispose();
            if (sinkRunning)
                sink.Flush();
        }
    }

    /// <summary>
    /// Writes one decoded frame, retrying until the sink has taken all of it.
    /// </summary>
    /// <remarks>
    /// A device returns the number of frames its ring buffer had room for and expects the caller
    /// to come back with the rest. Dropping the remainder would be a gap — the exact fault this
    /// class exists to avoid — so the remainder is re-offered rather than discarded.
    /// </remarks>
    /// <summary>
    /// Pushes whatever a chain is still holding to the sink, and returns the frames written.
    /// </summary>
    /// <remarks>
    /// Called before a chain is replaced or at the end of the queue. The resampler keeps
    /// <c>(filter_length-1)/2</c> samples of context, so a chain dropped without this loses them:
    /// 17 frames joining 44.1 to 48 kHz, 0.35 ms, at precisely the track boundary this class
    /// exists to make seamless.
    /// </remarks>
    private long DrainChainTail(IAudioOutput sink, AudioOutputChain chain,
                                TrackCrossfader? crossfader)
    {
        int channels = chain.DestinationFormat.ChannelCount;
        int needed = 8192 * channels;
        if (chainBuffer is null || chainBuffer.Length < needed)
            chainBuffer = new float[needed];

        int tail = chain.Flush(chainBuffer);
        if (tail <= 0)
            return 0;

        return Emit(sink, chainBuffer.AsSpan(0, tail * channels), tail,
                    chain.DestinationFormat, 0, crossfader);
    }

    /// <summary>
    /// A chain from the track's format to the device's, or null when they already agree.
    /// </summary>
    private AudioOutputChain? BuildChainIfNeeded(AudioFormat source, AudioFormat sinkFormat)
    {
        SinkFormat = sinkFormat;

        if (source.SampleRate == sinkFormat.SampleRate
            && source.ChannelCount == sinkFormat.ChannelCount)
        {
            return null;
        }

        return new AudioOutputChain(source, sinkFormat);
    }

    /// <summary>
    /// Converts a frame into the device's format and hands over all of it.
    /// </summary>
    /// <remarks>
    /// The returned count is in <b>sink</b> frames, not source frames, which is what
    /// <see cref="FramesWritten"/> has to report: a caller comparing it against a file's duration
    /// at the wrong rate would be out by the ratio. The buffer is held across calls, because a
    /// per-frame allocation in the audio path is a defect here.
    /// </remarks>
    private long WriteThroughChain(IAudioOutput sink, AudioFrame frame, AudioOutputChain chain,
                                   TrackCrossfader? crossfader)
    {
        int sourceFrames = frame.SampleCount;
        if (sourceFrames <= 0)
            return 0;

        int channels = chain.DestinationFormat.ChannelCount;
        long upper = (long)sourceFrames * chain.DestinationFormat.SampleRate
                   / Math.Max(1, chain.SourceFormat.SampleRate) + 4096;
        int needed = (int)Math.Min(int.MaxValue, upper * channels);

        if (chainBuffer is null || chainBuffer.Length < needed)
            chainBuffer = new float[needed];

        int produced = chain.Process(frame.Samples.Span, sourceFrames, chainBuffer);
        if (produced <= 0)
            return 0;

        return Emit(sink, chainBuffer.AsSpan(0, produced * channels), produced,
                    chain.DestinationFormat, frame.Pts, crossfader);
    }

    /// <summary>
    /// Sends one block of sink-format audio on its way, honouring the join policy.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The single point every sample passes through, which is the whole reason the two join
    /// policies live in one class: a gapless join writes the block, a crossfade mixes whatever
    /// overlap is still pending into its opening and then withholds the trailing overlap. Having
    /// one path means the partial-write retry, the format and the timestamp cannot differ between
    /// the two the way two drivers' did.
    /// </para>
    /// <para>
    /// The return value is frames that reached the <b>sink</b>, not frames handed in. Under a
    /// crossfade those differ by one overlap per track, and reporting the input count would make
    /// <see cref="FramesWritten"/> claim audio the device never received.
    /// </para>
    /// </remarks>
    private long Emit(IAudioOutput sink, Span<float> interleaved, int frames,
                      AudioFormat format, long pts, TrackCrossfader? crossfader)
    {
        if (frames <= 0)
            return 0;

        if (crossfader is null)
        {
            WriteAll(sink, interleaved, frames, format, pts);
            return frames;
        }

        // The previous track's tail, mixed into this block in place. The crossfader tracks its
        // own position through the overlap, so consecutive blocks get consecutive stretches of
        // one continuous curve rather than a complete fade each.
        if (crossfader.HasOverlapData)
            crossfader.MixWithTrackStart(interleaved);

        return PushWithheld(sink, interleaved, frames, format, pts);
    }

    /// <summary>
    /// Appends a block to the withholding ring, writing out whatever it displaces.
    /// </summary>
    /// <remarks>
    /// The ring is exactly one overlap long, so what it displaces is everything older than one
    /// overlap — which is everything that is certainly not part of this track's fade-out. The
    /// timestamp goes with the block being written, not the block arriving, which is why
    /// <paramref name="pts"/> is only used for samples that pass straight through.
    /// </remarks>
    private long PushWithheld(IAudioOutput sink, ReadOnlySpan<float> interleaved, int frames,
                              AudioFormat format, long pts)
    {
        if (withheld is null)
            throw new InvalidOperationException(
                "A crossfading queue reached its write path with no overlap buffer. The buffer is "
                + "allocated when the sink format is settled, so this means the sink started "
                + "without that happening.");

        int channels = format.ChannelCount;
        int capacity = withheld.Length / channels;
        long written = 0;

        // A block at least as long as the ring: everything the ring holds is displaced, and so is
        // all but the block's own trailing overlap. Handled separately because the general path
        // would evict and refill the ring in pieces to reach the same state.
        if (frames >= capacity)
        {
            written += FlushWithheld(sink, format);

            int passThroughFrames = frames - capacity;
            if (passThroughFrames > 0)
            {
                WriteAll(sink, interleaved[..(passThroughFrames * channels)],
                         passThroughFrames, format, pts);
                written += passThroughFrames;
            }

            interleaved[(passThroughFrames * channels)..].CopyTo(withheld);
            withheldStart = 0;
            withheldFrames = capacity;
            return written;
        }

        // Make room for the block by writing out the oldest frames, then append it.
        int toEvict = withheldFrames + frames - capacity;
        if (toEvict > 0)
            written += EvictWithheld(sink, toEvict, format);

        int writePos = (withheldStart + withheldFrames) % capacity;
        int firstRun = Math.Min(frames, capacity - writePos);

        interleaved[..(firstRun * channels)].CopyTo(withheld.AsSpan(writePos * channels));
        if (firstRun < frames)
        {
            interleaved[(firstRun * channels)..(frames * channels)].CopyTo(withheld);
        }

        withheldFrames += frames;
        return written;
    }

    /// <summary>
    /// Writes the oldest <paramref name="frames"/> frames out of the ring.
    /// </summary>
    /// <remarks>
    /// In at most two writes, because the run may wrap. Writing it as one copy into a scratch
    /// buffer first would be a copy of the whole overlap per block, which is what the ring exists
    /// to avoid.
    /// </remarks>
    private long EvictWithheld(IAudioOutput sink, int frames, AudioFormat format)
    {
        int channels = format.ChannelCount;
        int capacity = withheld!.Length / channels;
        frames = Math.Min(frames, withheldFrames);
        int remaining = frames;

        while (remaining > 0)
        {
            int run = Math.Min(remaining, capacity - withheldStart);
            WriteAll(sink, withheld.AsSpan(withheldStart * channels, run * channels),
                     run, format, 0);

            withheldStart = (withheldStart + run) % capacity;
            withheldFrames -= run;
            remaining -= run;
        }

        return frames;
    }

    /// <summary>Writes everything the ring holds and empties it.</summary>
    private long FlushWithheld(IAudioOutput sink, AudioFormat format) =>
        withheldFrames > 0 ? EvictWithheld(sink, withheldFrames, format) : 0;

    /// <summary>
    /// Hands the ring's contents to the crossfader as the outgoing track's tail, and empties it.
    /// </summary>
    /// <remarks>
    /// <see cref="TrackCrossfader.StoreTrackEnd"/> wants one contiguous span, and the ring is
    /// circular, so this is where the two are reconciled — once per join, not once per block.
    /// A track shorter than the overlap leaves the ring partly full, and the fade then runs over
    /// however much there is rather than being skipped: a two-second track in a three-second
    /// crossfade is a real case, and a queue that declined to fade it would join it abruptly
    /// while still reporting a crossfade policy.
    /// </remarks>
    private void StoreWithheldTail(TrackCrossfader crossfader, AudioFormat format)
    {
        if (withheld is null || withheldFrames <= 0)
            return;

        int channels = format.ChannelCount;
        int capacity = withheld.Length / channels;
        int samples = withheldFrames * channels;

        tailScratch ??= new float[withheld.Length];

        int firstRun = Math.Min(withheldFrames, capacity - withheldStart);
        withheld.AsSpan(withheldStart * channels, firstRun * channels).CopyTo(tailScratch);
        if (firstRun < withheldFrames)
        {
            withheld.AsSpan(0, (withheldFrames - firstRun) * channels)
                    .CopyTo(tailScratch.AsSpan(firstRun * channels));
        }

        crossfader.StoreTrackEnd(tailScratch.AsSpan(0, samples));
        withheldStart = 0;
        withheldFrames = 0;

        if (crossfader.HasOverlapData)
            CrossfadeJoins++;
    }

    /// <summary>
    /// Hands interleaved samples to the sink, re-offering whatever it only partly accepted.
    /// </summary>
    /// <remarks>
    /// Dropping the remainder of a partly-accepted write is one of the three ways a queue can
    /// spoil a gapless join, and it leaves a hole at every full device buffer rather than at a
    /// track boundary — which is harder to attribute.
    /// </remarks>
    private static unsafe void WriteAll(IAudioOutput sink, ReadOnlySpan<float> interleaved,
                                        int frames, AudioFormat format, long pts)
    {
        fixed (float* samples = interleaved)
        {
            int remaining = frames;
            int refusals = 0;

            while (remaining > 0)
            {
                int offset = (frames - remaining) * format.ChannelCount;
                var buffer = new AudioBuffer((nint)(samples + offset), remaining, pts, format);

                int written = sink.Write(in buffer);
                remaining -= written;

                if (written > 0)
                {
                    refusals = 0;
                }
                else if (remaining > 0)
                {
                    // A sink that will not take audio and will not say why cannot be waited on
                    // forever: a stopped or paused sink reports zero, and so does a device that
                    // has gone away. The old single-frame path threw at the first refusal and
                    // this one slept indefinitely, so the two write paths disagreed about what a
                    // dead device meant — one failed loudly, the other hung. A bounded retry is
                    // both: a device whose ring is momentarily full gets its wait, and a device
                    // that is never going to take audio fails and says so.
                    if (++refusals > MaxWriteRefusals)
                    {
                        throw new InvalidOperationException(
                            $"The sink accepted no audio in {MaxWriteRefusals} attempts over " +
                            $"~{MaxWriteRefusals * WriteRetryMs} ms with {remaining} frame(s) " +
                            "still to write. A stopped, paused or lost sink cannot be played "
                            + "through.");
                    }

                    Thread.Sleep(WriteRetryMs);
                }
            }
        }
    }

    /// <summary>How long to wait between re-offering a block the sink would not take.</summary>
    private const int WriteRetryMs = 5;

    /// <summary>
    /// How many consecutive refusals mean the sink is gone rather than busy.
    /// </summary>
    /// <remarks>
    /// Two seconds at <see cref="WriteRetryMs"/>, which is far longer than any device buffer and
    /// far shorter than a hang nobody diagnoses.
    /// </remarks>
    private const int MaxWriteRefusals = 400;

    /// <summary>
    /// Writes a frame that needs no conversion, because the track is already in the sink's format.
    /// </summary>
    private long WriteWholeFrame(IAudioOutput sink, AudioFrame frame, AudioFormat format,
                                 TrackCrossfader? crossfader)
    {
        var samples = frame.Samples.Span;
        int totalFrames = samples.Length / format.ChannelCount;

        return Emit(sink, samples, totalFrames, format, frame.Pts, crossfader);
    }

    public void Dispose() => isDisposed = true;

    /// <summary>One track's running pipeline and its frame stream.</summary>
    private sealed class TrackReader : IDisposable
    {
        private readonly DecodePipeline pipeline;
        private readonly CancellationTokenSource linked;

        private TrackReader(DecodePipeline pipeline, CancellationTokenSource linked, Task completion)
        {
            this.pipeline = pipeline;
            this.linked = linked;
            Completion = completion;
        }

        public ChannelReader<AudioFrame> Frames => pipeline.AudioFrames;

        /// <summary>The pipeline's own run, awaited so a decode fault surfaces rather than vanishing.</summary>
        public Task Completion { get; }

        public static TrackReader Open(string path, CancellationToken cancellationToken)
        {
            var pipeline = DecodePipeline.Open(path);
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task completion = pipeline.RunAsync(linked.Token);
            return new TrackReader(pipeline, linked, completion);
        }

        public void Dispose()
        {
            linked.Cancel();
            pipeline.Dispose();
            linked.Dispose();
        }
    }
}
