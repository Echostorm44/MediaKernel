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
/// Processes one block of audio in place, immediately before it reaches the device.
/// </summary>
/// <param name="interleaved">
/// The block, interleaved, in the DEVICE's format. Exactly <paramref name="frames"/> frames long.
/// Writes to it are what the device plays.
/// </param>
/// <param name="frames">Frames per channel in the block.</param>
/// <param name="format">
/// The format the device was opened in - not any track's format. A device change raises this with
/// a new format, so a processor holding filter state keyed to a sample rate must watch it.
/// </param>
/// <remarks>
/// <para>
/// CALLED ON THE AUDIO THREAD, SO IT MUST NOT BLOCK, ALLOCATE OR THROW. It runs inside the write
/// path, between the decode loop and the device, and the device is waiting: a lock taken here is
/// a dropout, an allocation here is a dropout at the next collection, and an exception here takes
/// the whole run down. A processor that needs to talk to a UI leaves a value behind for the UI to
/// read, which is what <see cref="SampleTap"/> is for.
/// </para>
/// <para>
/// IN PLACE, AND EXACTLY ONCE PER BLOCK, IN THE ORDER THE AUDIO IS HEARD. That is the contract a
/// stateful processor - an equaliser, a compressor, a limiter - actually needs, and it is why the
/// hook is where it is rather than somewhere more obvious. Hooked onto decoded frames instead, a
/// processor would see each track's audio separately and in the wrong units: before the
/// conversion chain the rate is the FILE's, not the device's; before the crossfader the two
/// tracks' overlap has not been mixed yet, so a limiter would be looking at neither of the two
/// signals that will actually be played; and a block the device only partly accepts is re-offered,
/// so a hook inside the retry would process the remainder twice.
/// </para>
/// </remarks>
public delegate void AudioDspProcessor(Span<float> interleaved, int frames, AudioFormat format);

/// <summary>A queued track that could not be played, or not to its end.</summary>
/// <param name="Id">The track's id in the queue, which may have left the queue since.</param>
/// <param name="Path">The file.</param>
/// <param name="Error">What went wrong with it.</param>
public readonly record struct TrackFailure(long Id, string Path, Exception Error);

/// <summary>
/// Which part of a file to play: from <see cref="TrackTrim.Start"/>, optionally stopping at
/// <see cref="TrackTrim.Stop"/>.
/// </summary>
/// <remarks>
/// <para>
/// A TRIM END IS A TRACK END, not a cut, and that is the whole reason this belongs in the queue
/// rather than in a caller that stops and restarts it. A trimmed track joins the next one by
/// whatever <see cref="TrackQueue.Join"/> says: gaplessly, or through the crossfade, with the
/// overlap taken from the audio just before the trim point. A caller doing this from outside -
/// seeking in, watching the clock and skipping out - gets a seam at every trim no matter how
/// carefully it is written, because the audio it needs for the fade is audio it has decided not
/// to play.
/// </para>
/// <para>
/// BOTH ARE IN THE FILE'S OWN TIMELINE; POSITION AND SEEK ARE NOT. What a listener is shown is
/// the trimmed region, so <see cref="TrackQueue.Position"/> is zero at <see cref="TrackTrim.Start"/>
/// and <see cref="TrackQueue.SeekTo"/> takes a position within the region. The two timelines have
/// to differ somewhere and this is the only division that does not make a player's progress bar
/// start partway along.
/// </para>
/// </remarks>
public readonly record struct TrackTrim
{
    /// <summary>Builds a trim, checking it describes a region with audio in it.</summary>
    /// <param name="start">
    /// Where in the file playback begins. Zero plays from the beginning, which costs nothing: the
    /// reader is opened with no start time at all rather than with a seek to zero.
    /// </param>
    /// <param name="stop">
    /// Where in the file playback ends, measured in the FILE's timeline and not from
    /// <paramref name="start"/>. Null plays to the end of the file.
    /// </param>
    /// <remarks>
    /// NOT A POSITIONAL RECORD, AND THE VALIDATION IS WHY. A primary constructor cannot be given
    /// a body that rejects its own arguments, and `init` setters would let `with` build an invalid
    /// trim past whatever check a constructor made. So the two values are get-only and this is
    /// the only way in. Checked here rather than when the queue reaches the track, which is
    /// halfway through an album, on the decode thread, where the only thing a throw can do is end
    /// playback. A stop at or before the start is the mistake that produces a track of zero
    /// length - and zero output is a failure in this project, never a pass.
    /// </remarks>
    public TrackTrim(TimeSpan start, TimeSpan? stop)
    {
        if (start < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(start), start, "A trim cannot start before the file does.");
        }

        if (stop is { } end && end <= start)
        {
            throw new ArgumentOutOfRangeException(
                nameof(stop), end,
                $"A trim stopping at {end} cannot start at {start}: that region holds no audio, "
                + "and a track of zero length is a silent failure rather than a short track.");
        }

        Start = start;
        Stop = stop;
    }

    /// <summary>Plays from <paramref name="start"/> to the end of the file.</summary>
    /// <param name="start">Where in the file playback begins.</param>
    public TrackTrim(TimeSpan start) : this(start, null)
    {
    }

    /// <summary>Where in the file playback begins.</summary>
    public TimeSpan Start { get; }

    /// <summary>Where in the file playback ends, or null to play to the end of the file.</summary>
    public TimeSpan? Stop { get; }

    /// <summary>How long the trimmed region is, or null when it runs to the end of the file.</summary>
    public TimeSpan? Duration => Stop is { } stop ? stop - Start : null;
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
    // =============================================================================================
    // THE QUEUE IS MUTABLE WHILE IT PLAYS, AND AN INDEX IS NOT AN IDENTITY
    //
    // `tracks` was a List<string> filled in the constructor and indexed by the decode loop with no
    // synchronisation at all. Adding to it while a track played was a data race on the list, and
    // removing from it was worse than a race: the loop's `i` is a POSITION, so deleting anything
    // ahead of the playing track silently repoints `i` at a different file. The symptom is not a
    // crash. It is the queue playing the wrong track, with a correct-looking frame count, a
    // correct-looking CurrentTrackIndex and a TrackStarted event naming the file that is not
    // playing.
    //
    // So every track carries an id that survives every edit, and the loop names what it is playing
    // by id. The index is still what the loop walks - a queue IS an order - but `playIndex` is
    // owned by `queueLock` and every mutator ADJUSTS it so that it still names the same track.
    // That is the whole correctness argument: an insert before the playing track pushes the index
    // up, a remove before it pulls the index down, a reorder re-derives it from the id, and a
    // remove OF the playing track leaves the index naming whatever took its place and ends the
    // track - which is what a listener means by removing what they are hearing.
    //
    // AND THE LOOKAHEAD IS VALIDATED BY PATH, NOT TRUSTED BY INDEX. `next` is a decoder already
    // running on the file that was after the playing one when the pass began. After an edit or a
    // skip it can be the wrong file, and a wrong lookahead is undetectable downstream: the audio
    // is a real track, decoded correctly, in the right format, with a plausible length. Comparing
    // its path against the track about to be played is a check that cannot be fooled by any
    // sequence of edits, where an invalidation flag has to be set correctly by every one of them.
    // =============================================================================================

    /// <summary>A queued track, with an identity that survives every edit to the queue.</summary>
    /// <remarks>
    /// The id is what a caller holds on to. A position is not usable as a handle on a queue that
    /// can be reordered under it - by the time a UI's click arrives, index 4 may be a different
    /// track - and a path is not unique, because a queue may legitimately hold the same file twice.
    /// </remarks>
    public readonly record struct QueuedTrack(long Id, string Path);

    private readonly List<QueuedTrack> tracks;
    private readonly List<long> framesPerTrack = [];
    private bool isDisposed;

    /// <summary>
    /// Guards <see cref="tracks"/> and <see cref="playIndex"/> together, because the meaning of
    /// the index depends entirely on the contents of the list.
    /// </summary>
    private readonly object queueLock = new();

    /// <summary>The position the decode loop is playing. Read and written under <see cref="queueLock"/>.</summary>
    private int playIndex;

    /// <summary>Ids are never reused, so a stale handle is refused rather than matching a new track.</summary>
    private long nextTrackId = 1;

    /// <summary>
    /// Source frames this pass may still take before the trim's stop point, or -1 for no limit.
    /// </summary>
    /// <remarks>
    /// COUNTED IN SOURCE FRAMES, NOT DEVICE FRAMES, which is what makes the stop point exact. The
    /// trim is a position in the file, so the limit belongs on the side of the conversion chain
    /// where the file's own sample rate applies; measured after the chain it would be the file's
    /// position rescaled and rounded, and a 44.1-to-48 kHz chain would put the cut a sample or
    /// two out. It is also the same thing ffmpeg's -ss and -t do, which is what lets the gate
    /// compare against them.
    /// </remarks>
    private long sourceFrameLimit = -1;

    /// <summary>Source frames taken this pass, against <see cref="sourceFrameLimit"/>.</summary>
    private long sourceFramesThisPass;

    /// <summary>Where in the FILE this pass was opened, for working the limit out.</summary>
    private long openedAtTicks;

    /// <summary>The trim's stop point in the file's timeline, or -1 for none.</summary>
    private long trimStopTicks = -1;

    /// <summary>Set when the track being played is removed from under the loop.</summary>
    private volatile bool currentTrackRemoved;

    private const long NoTrackRequested = 0;

    /// <summary>The id a skip is heading for, or <see cref="NoTrackRequested"/>.</summary>
    private long requestedTrackId = NoTrackRequested;

    // =============================================================================================
    // THE DRIVER'S LIVE STATE
    //
    // These were local variables inside PlayAsync, and moving them out is the whole point of this
    // change rather than tidying. A player has to accept pause, seek, skip, a queue edit and a
    // device change WHILE audio is running, and a command arriving from a UI thread needs
    // somewhere to land. State that lives in a method's frame has nowhere: the only thing a
    // caller could do to a one-shot `Task` was cancel it, which is why TrackQueue could play an
    // album and nothing else.
    //
    // THE CLASS WAS ALREADY HALF A DRIVER AND THAT WAS THE HAZARD. `withheld`, `withheldStart`,
    // `withheldFrames`, `tailScratch` and `chainBuffer` below were instance fields already, so
    // two concurrent PlayAsync calls on one queue have always shared an overlap ring and a
    // conversion buffer. Nothing said so and nothing stopped it. Now that every piece of the
    // state is on the instance the hazard is total rather than partial, so it is guarded by
    // `running` instead of being left to the caller to know about - and the guard is a gated row,
    // because a reentrancy bug that corrupts an audio ring does not announce itself.
    //
    // ONE THREAD TOUCHES ALL OF IT. The decode loop owns these; a caller's Pause, Resume or (to
    // come) SeekTo records an INTENT and the loop acts on it at a frame boundary. That is not
    // ceremony: the sink, the chain, the crossfader and the overlap ring are all mid-operation
    // during a write, and a UI thread calling sink.Pause() while WriteAll is re-offering a
    // partly-accepted block is a race whose symptom is a glitch nobody can reproduce.
    // =============================================================================================

    /// <summary>The track being decoded, or -1 before playback starts.</summary>
    /// <remarks>
    /// <para>
    /// DERIVED FROM THE ID, NOT STORED, and it was stored first: an edit adjusted the loop's
    /// position and left this reading whatever it had been set to when the track began. The audio
    /// was right and the reported index was a track behind, which a now-playing panel renders as
    /// the wrong row highlighted - and the gate caught it on its first run.
    /// </para>
    /// <para>
    /// A position changes when the queue is edited around the playing track even though the same
    /// audio keeps playing, so asking the list where the playing id IS cannot go stale by
    /// construction. -1 means nothing is playing, or that the playing track has been removed from
    /// the queue and is finishing.
    /// </para>
    /// </remarks>
    public int CurrentTrackIndex
    {
        get
        {
            lock (queueLock)
                return CurrentTrackId == 0 ? -1 : IndexOfIdLocked(CurrentTrackId);
        }
    }

    /// <summary>The id of the track being decoded, or 0 before playback starts.</summary>
    public long CurrentTrackId { get; private set; }

    private IAudioOutput? sink;
    private AudioFormat sourceFormat;
    private AudioFormat deviceFormat;
    private AudioOutputChain? chain;
    private TrackCrossfader? crossfader;
    private ReplayGainNormalizer? normalizer;
    private ReplayGainNormalizer? levelling;
    private Lookahead? next;
    private bool sinkRunning;
    private long framesThisTrack;

    /// <summary>
    /// Set while a run is in progress, so a second one is refused rather than interleaved.
    /// </summary>
    private int running;

    // ---- the pause path -------------------------------------------------------------------------
    //
    // PAUSE IS NOT CANCEL AND IT IS NOT sink.Pause() ON ITS OWN, and both halves of that cost
    // something to get wrong.
    //
    // Cancel tears the run down: the readers are disposed, the chain's tail is dropped and the
    // overlap ring is flushed, so resuming would mean starting the track again. A listener who
    // pressed pause and lost their place has been given the wrong thing.
    //
    // And pausing ONLY the sink deadlocks this class specifically. A paused IAudioOutput reports
    // zero frames written - FileAudioOutput.Write says so outright - and WriteAll treats a run of
    // zeroes as a device that has gone away: after MaxWriteRefusals it throws, which at
    // WriteRetryMs is about two seconds. So a sink paused under a running decode loop does not
    // pause, it fails, and it fails with a message about a lost device. The loop therefore stops
    // offering audio FIRST and pauses the device second.
    //
    // The hot path is one volatile read of `pauseRequested` per frame and nothing else - no lock,
    // no allocation - because the common case is that nobody has pressed anything. The state
    // transitions take a lock, which is correct for a control path touched by a human and far
    // safer than being clever about two threads agreeing on when a device is paused.

    // ---- position and seeking -------------------------------------------------------------------
    //
    // WHAT A HOST ACTUALLY WANTS FROM A POSITION, which is not what is easiest to report.
    //
    // It is read often - every repaint of a progress bar, so tens of times a second - and it must
    // cost nothing and must not touch the device. So it is a single long, written by the decode
    // loop after each block and read with one volatile read. No lock, no device call, no
    // arithmetic at the call site.
    //
    // IT IS THE AUDIO BEING HEARD, NOT THE AUDIO DECODED, and those differ by more than people
    // expect: the decoder runs ahead into the pipeline's bounded channel, the conversion chain
    // holds half a filter, a crossfading queue deliberately withholds a whole overlap, and the
    // device itself is sitting on a buffer. Reporting decoded position would put the progress bar
    // seconds ahead of the sound. So this counts frames that REACHED THE SINK and then subtracts
    // the device's own latency, which is read once when the device opens rather than per query -
    // a latency that changed mid-stream would be a device change, and that is its own bullet.
    //
    // IT IS WITHIN THE CURRENT TRACK, which is what a player shows beside a track name. The
    // anchor resets at every track boundary, and a seek sets it to the seek target.

    /// <summary>Sentinel for "no seek has been asked for", since tick 0 is a legal target.</summary>
    private const long NoSeekRequested = -1;

    private long requestedSeekTicks = NoSeekRequested;

    /// <summary>The track the pending seek is within. Under <see cref="queueLock"/>.</summary>
    private long requestedSeekTrack;

    /// <summary>
    /// Where the track <see cref="startAtTrack"/> begins the next time it is played, for a skip or
    /// a run that starts part way in. Under <see cref="queueLock"/>, and spent when used.
    /// </summary>
    private long startAtTicks;

    private long startAtTrack = NoTrackRequested;
    private long positionTicks;
    private long anchorTicks;

    /// <summary>The frame of <see cref="trackFrames"/> that <see cref="anchorTicks"/> is the time of.</summary>
    private long anchorFrame;

    /// <summary>
    /// Frames of the tracks taken to be written, and frames the device has taken for them. The two
    /// go apart when <see cref="Speed"/> is not 1.
    /// </summary>
    private long trackFrames;
    private long deviceFrames;

    /// <summary>
    /// Which frame of the tracks a frame of the device stands for: a line through the last of
    /// these, straight between them and at normal speed after the last. One is added for each
    /// block that was not written at normal speed.
    /// </summary>
    private readonly (long Device, long Track)[] marks = new (long, long)[1024];
    private int lastMark;
    private int markCount;

    private void Mark(long device, long track)
    {
        if (markCount > 0 && marks[lastMark].Device == device)
        {
            marks[lastMark].Track = track;
            return;
        }

        lastMark = (lastMark + 1) % marks.Length;
        markCount = Math.Min(markCount + 1, marks.Length);
        marks[lastMark] = (device, track);
    }

    /// <summary>From the device's next frame on, the tracks are so many frames further.</summary>
    private void MarkJump(long frames)
    {
        // Two marks at one place, so that what came before it is counted as it was.
        Mark(deviceFrames, TrackFrameAt(deviceFrames));
        long track = marks[lastMark].Track + frames;
        lastMark = (lastMark + 1) % marks.Length;
        markCount = Math.Min(markCount + 1, marks.Length);
        marks[lastMark] = (deviceFrames, track);
    }

    private long TrackFrameAt(long device)
    {
        if (markCount == 0)
            return device;

        (long Device, long Track) later = marks[lastMark];
        if (device >= later.Device)
            return later.Track + (device - later.Device);

        for (int back = 1; back < markCount; back++)
        {
            (long Device, long Track) mark = marks[(lastMark - back + marks.Length) % marks.Length];
            if (device >= mark.Device)
            {
                return mark.Track + (long)((later.Track - mark.Track) * (double)(device - mark.Device)
                                           / (later.Device - mark.Device));
            }
            later = mark;
        }

        return later.Track + (device - later.Device);
    }

    private PauseShortener? pauses;
    private AudioFormat pausesFormat;
    private long longestPauseTicks;
    private long pausesLeftOut;

    /// <summary>
    /// The longest pause left in speech: from a longer one the middle is taken out. Null, the
    /// default, leaves everything in. From 100 ms to 5 s, at any time and from any thread.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Meant for speech. A pause is what stays near the quietest the recording gets and well
    /// under the voice, so one that is noisy throughout is left as it is. What is left of a pause
    /// is half its beginning and half its end, so that no word loses its own.
    /// </para>
    /// <para>
    /// As with <see cref="Speed"/>, everything stays in the tracks' own time: <see cref="Position"/>
    /// steps over what was taken out. 500 ms is a pause that still sounds like one.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Outside those limits.</exception>
    public TimeSpan? LongestPause
    {
        get => Volatile.Read(ref longestPauseTicks) is > 0 and var ticks ? TimeSpan.FromTicks(ticks) : null;
        set
        {
            if (value is { TotalMilliseconds: not (>= 100 and <= 5000) })
                throw new ArgumentOutOfRangeException(nameof(value), value, "A pause of 100 ms to 5 s can be the longest.");
            Volatile.Write(ref longestPauseTicks, value?.Ticks ?? 0);
        }
    }

    /// <summary>How much <see cref="LongestPause"/> has taken out in this run, in the tracks' own time.</summary>
    public TimeSpan PausesLeftOut => TimeSpan.FromTicks(Volatile.Read(ref pausesLeftOut));

    private double speed = 1;
    private SpeechTempo? tempo;
    private AudioFormat tempoFormat;

    /// <summary>The slowest <see cref="Speed"/>.</summary>
    public const double MinimumSpeed = 0.5;

    /// <summary>The fastest <see cref="Speed"/>.</summary>
    public const double MaximumSpeed = 3;

    /// <summary>
    /// How fast the tracks are played, at the same pitch: 1 for normal, from
    /// <see cref="MinimumSpeed"/> to <see cref="MaximumSpeed"/>. May be set at any time and from
    /// any thread, and stays for the tracks after.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Meant for speech, through <see cref="SpeechTempo"/>. At 1 the samples are not touched.
    /// A change is heard as soon as the device has played what it holds, and makes no click.
    /// </para>
    /// <para>
    /// Everything here stays in the tracks' own time: <see cref="Position"/> runs at twice the
    /// speed of a clock when this is 2, and <see cref="SeekTo"/>, <see cref="TrackTrim"/>,
    /// <see cref="FramesPerTrack"/> and <see cref="FramesWritten"/> mean what they mean at 1. A
    /// crossfade is as much of each track as ever and so goes by faster. <see cref="Dsp"/> comes
    /// after it.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">Outside those limits, or not a number.</exception>
    public double Speed
    {
        get => Volatile.Read(ref speed);
        set
        {
            if (!(value is >= MinimumSpeed and <= MaximumSpeed))
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    $"Speed is from {MinimumSpeed} to {MaximumSpeed}.");
            Volatile.Write(ref speed, value);
        }
    }
    private bool seekPending;


    /// <summary>
    /// How far into the CURRENT track the audio now being heard is.
    /// </summary>
    /// <remarks>
    /// Cheap enough to poll from a UI repaint: one volatile read of a long. Zero before anything
    /// has been written, and reset at each track boundary - use <see cref="CurrentTrackIndex"/>
    /// to know which track it is within.
    ///
    /// Immediately after <see cref="SeekTo"/> it reports the SEEK TARGET, before the decode loop
    /// has reached the new position. That is deliberate: a host that moves a scrubber and then
    /// reads the position back must not be told the old place, or the scrubber jumps back under
    /// the user's finger for as long as the re-open takes.
    /// </remarks>
    public TimeSpan Position => TimeSpan.FromTicks(Volatile.Read(ref positionTicks));

    /// <inheritdoc cref="Position"/>
    public long PositionTicks => Volatile.Read(ref positionTicks);

    /// <summary>
    /// Moves playback to <paramref name="position"/> within the current track.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Safe from any thread, and like <see cref="Pause"/> it records an intent rather than doing
    /// the work: the reader being seeked is the one the decode loop is enumerating, and a reader
    /// cannot be replaced from inside its own enumeration. The loop notices at the next frame
    /// boundary, drops the frame in hand, and comes back round on the same track with a start
    /// time.
    /// </para>
    /// <para>
    /// A SEEK IS A RE-OPEN. DecodePipeline has no in-place seek and neither does the one gated
    /// seeker in this project - MediaPlayer disposes its pipeline and constructs a new one with
    /// StartTime set, and this does the same thing for the same reason.
    /// </para>
    /// <para>
    /// WHAT A SEEK THROWS AWAY IS THE INTERESTING PART, and it is the opposite of what a track
    /// join keeps. At a gapless join the conversion chain is left alone on purpose, because a
    /// fresh chain resets the resampler's phase and puts a discontinuity in the seam. Across a
    /// seek there is no seam to protect - the listener asked for a discontinuity - and everything
    /// still held belongs to the OLD position: the chain's tail, the crossfade overlap the ring
    /// is withholding, and whatever the crossfader has stored as a track ending. Drained or
    /// mixed rather than dropped, those would play the old position's audio after the new one had
    /// been asked for, which sounds like a stutter and reads, in a frame count, like a working
    /// seek.
    /// </para>
    /// <para>
    /// A negative position is clamped to zero. A position past the end of the track yields no
    /// frames and the track ends, which moves the queue on - the honest outcome, and better than
    /// a refusal that makes a host clamp against a duration it may not have.
    /// </para>
    /// </remarks>
    public void SeekTo(TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);

        long target = position.Ticks < 0 ? 0 : position.Ticks;

        lock (queueLock)
        {
            // THE TRACK IS PART OF THE REQUEST. A seek made in a track's last moments can be
            // noticed after the queue has moved on, and applied then it would land the listener
            // three minutes into a song they had not reached.
            requestedSeekTrack = CurrentTrackId;

            // The reported position moves FIRST, so a host reading it back straight away sees
            // where it asked to go rather than where the decoder still is.
            Volatile.Write(ref positionTicks, target);
            Interlocked.Exchange(ref requestedSeekTicks, target);
        }

        WakeIfPaused();
    }

    /// <summary>
    /// Recomputes the reported position from what has reached the sink.
    /// </summary>
    /// <remarks>
    /// Called on every offer to the sink, so some fifteen milliseconds apart while the device is full,
    /// and once more when a run ends. What
    /// the device still holds is subtracted, because that has not been heard, and is asked for each
    /// time: a figure read once, and a count that moved only when a whole block had gone, were out by
    /// as much as a block. Floored at the anchor, since at the start of a track the device is still
    /// playing the one before it.
    /// </remarks>
    private void UpdatePosition()
    {
        int rate = deviceFormat.SampleRate;
        long heard = 0;

        if (rate > 0 && sinkRunning && sink is not null)
            heard = Math.Max(0, TrackFrameAt(deviceFrames - (sink.GetHeldMicroseconds() * rate / 1_000_000)) - anchorFrame);

        lock (queueLock)
        {
            // Where a seek is going has been published, and is not to be taken back by where
            // playback still is.
            if (Volatile.Read(ref requestedSeekTicks) >= 0 && requestedSeekTrack == CurrentTrackId)
                return;

            Volatile.Write(ref positionTicks,
                           anchorTicks + (rate > 0 ? heard * TimeSpan.TicksPerSecond / rate : 0));
        }
    }

    /// <summary>
    /// Throws away everything still holding audio from before a seek.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Four things hold it and each would betray the seek differently.
    /// </para>
    /// <para>
    /// THE CHAIN IS DISPOSED WITHOUT BEING DRAINED, which is the one place in this class that is
    /// true. Everywhere else a chain is flushed before it is replaced, because the resampler's
    /// half filter of context is real audio at a track seam. Here that context is the old
    /// position's audio, so draining it would write it after the seek.
    /// </para>
    /// <para>
    /// THE WITHHELD RING IS CLEARED RATHER THAN FLUSHED. Flushing is what happens at the end of
    /// a queue, where the overlap has no next track to be mixed into and belongs at the end of
    /// the audio. After a seek it belongs nowhere.
    /// </para>
    /// <para>
    /// THE CROSSFADER IS REBUILT rather than reset, because it has no reset and adding one would
    /// mean reaching into a class the crossfade gates hold to a bit-exact comparison against
    /// ffmpeg. A seek is a human action a few times a minute at most, so the allocation is free
    /// in the only sense that matters, and a fresh instance provably has no stored overlap.
    /// </para>
    /// <para>
    /// AND THE DEVICE IS FLUSHED, so what it has already buffered does not play on through the
    /// seek. Not every sink can - a stream sink has nothing to drop - but a real endpoint holds
    /// tens of milliseconds and that is audible.
    /// </para>
    /// </remarks>
    private void DiscardAudioBeforeSeek(IAudioOutput sink)
    {
        DropHeldAudio();
        recent?.Clear();

        if (sinkRunning)
            sink.Flush();
    }

    /// <summary>The last audio the sink took, for a device change to write again.</summary>
    private RecentAudio? recent;

    /// <summary>What a device change threw away and the new device has not yet been given.</summary>
    private float[] unheard = [];

    /// <summary>
    /// Gives the new device what the old one had not played. Not while paused, when a device takes
    /// nothing, so it is then done on resuming.
    /// </summary>
    private void WriteUnheard(IAudioOutput sink)
    {
        if (unheard.Length == 0)
            return;

        float[] again = unheard;
        unheard = [];
        WriteProcessed(sink, again, again.Length / deviceFormat.ChannelCount, deviceFormat, 0);
    }

    /// <summary>A ring of the last samples written.</summary>
    private sealed class RecentAudio(int samples, int channels)
    {
        private readonly float[] ring = new float[samples];
        private int end;
        private int count;

        public void Add(ReadOnlySpan<float> written)
        {
            if (written.Length > ring.Length)
                written = written[^ring.Length..];

            int run = Math.Min(written.Length, ring.Length - end);
            written[..run].CopyTo(ring.AsSpan(end));
            written[run..].CopyTo(ring);
            end = (end + written.Length) % ring.Length;
            count = Math.Min(count + written.Length, ring.Length);
        }

        /// <summary>The last frames, or as many as there are.</summary>
        public float[] Last(int frames)
        {
            var last = new float[(int)Math.Min((long)frames * channels, count)];
            int start = (end - last.Length + ring.Length) % ring.Length;
            int run = Math.Min(last.Length, ring.Length - start);
            ring.AsSpan(start, run).CopyTo(last);
            ring.AsSpan(0, last.Length - run).CopyTo(last.AsSpan(run));
            return last;
        }

        public void Clear() => count = 0;
    }

    /// <summary>Forgets everything that has been decoded and not yet written.</summary>
    private void DropHeldAudio()
    {
        unheard = [];
        if (tempo is { HeldFrames: > 0 } || pauses is not null)
        {
            tempo?.Reset();
            pauses?.Reset();
            MarkJump(trackFrames - TrackFrameAt(deviceFrames));
        }

        chain?.Dispose();
        chain = sinkRunning ? BuildChainIfNeeded(sourceFormat, deviceFormat) : null;

        withheldStart = 0;
        withheldFrames = 0;

        if (crossfader is not null)
        {
            crossfader = new TrackCrossfader(deviceFormat.SampleRate, deviceFormat.ChannelCount,
                                             CrossfadeDuration.TotalSeconds)
            {
                FadeOutCurve = CrossfadeOutCurve,
                FadeInCurve = CrossfadeInCurve
            };
        }
    }

    private readonly object pauseLock = new();
    private volatile bool pauseRequested;
    private TaskCompletionSource? resumeSignal;

    /// <summary>True while playback is held, whether or not a run is in progress.</summary>
    /// <remarks>
    /// Readable from any thread. It reports the REQUEST rather than the device, because those
    /// differ for as long as it takes the decode loop to reach a frame boundary, and a UI that
    /// showed the device's view would flicker back for one frame after a click.
    /// </remarks>
    public bool IsPaused => pauseRequested;

    /// <summary>
    /// Holds playback at the next frame boundary, keeping the queue's place.
    /// </summary>
    /// <remarks>
    /// Safe to call from any thread, before a run starts or during one, and a no-op when already
    /// paused. Pausing before <see cref="PlayAsync"/> is not a trick: it is how a host starts a
    /// track already paused, which it cannot do by any other route.
    ///
    /// NOT SAMPLE-LOSING, AND THAT IS ASSERTED RATHER THAN HOPED. The hold happens between whole
    /// frames, before the frame is handed to the chain, so nothing in flight is discarded and the
    /// resampler's phase is untouched. A pause that dropped the frame it was holding would put a
    /// gap in the audio at a moment the listener chose, which in a class whose purpose is a
    /// sample-exact join is the worst place for one.
    /// </remarks>
    public void Pause()
    {
        lock (pauseLock)
            pauseRequested = true;
    }

    /// <summary>Releases a hold taken by <see cref="Pause"/>.</summary>
    /// <remarks>
    /// A no-op when not paused. The signal is completed under the lock so a Resume that arrives
    /// before the loop has noticed the pause cannot be missed - without that ordering the loop
    /// would create its wait after the only completion had already happened, and the queue would
    /// stay paused with nothing left to release it.
    /// </remarks>
    public void Resume()
    {
        lock (pauseLock)
        {
            pauseRequested = false;
            resumeSignal?.TrySetResult();
            resumeSignal = null;
        }
    }

    /// <summary>Pauses if playing and resumes if paused.</summary>
    public void TogglePause()
    {
        lock (pauseLock)
        {
            if (pauseRequested)
            {
                pauseRequested = false;
                resumeSignal?.TrySetResult();
                resumeSignal = null;
            }
            else
            {
                pauseRequested = true;
            }
        }
    }

    /// <summary>
    /// Returns at once unless a pause is pending, in which case it waits for the resume.
    /// </summary>
    /// <remarks>
    /// Called once per decoded frame, so the fast path matters: a volatile read and a return.
    ///
    /// The device is paused and resumed around the wait rather than by the caller of
    /// <see cref="Pause"/>, which is what keeps every touch of the sink on one thread. The
    /// re-check inside the lock is the race that matters - a Resume between the volatile read and
    /// the lock means there is nothing to wait for, and waiting anyway would hang on a signal
    /// nobody is going to complete.
    /// </remarks>
    private async Task HonourPauseAsync(CancellationToken cancellationToken)
    {
        while (pauseRequested)
        {
            Task wait;

            // The signal exists before the requests are looked at, so one that arrives after the
            // look has something to complete.
            lock (pauseLock)
            {
                if (!pauseRequested)
                    break;

                resumeSignal ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                wait = resumeSignal.Task;
            }

            if (!devicePaused && sinkRunning && sink is not null)
            {
                sink.Pause();
                devicePaused = true;
                UpdatePosition();
            }

            // A REQUEST MADE WHILE PAUSED IS CARRIED OUT WHILE PAUSED. All of them used to wait
            // for the resume, so headphones chosen during a pause got the first moment of sound
            // from the speakers, and a skip left the old track's name on the screen.
            HonourDeviceChange();

            if (CommandPending)
                return;

            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (devicePaused)
        {
            devicePaused = false;
            sink?.Resume();
            if (sink is not null)
                WriteUnheard(sink);
        }
    }

    /// <summary>
    /// Whether the device is held. It outlives a single wait, because a seek or a skip made while
    /// paused leaves the frame loop and comes back to it with the pause still on.
    /// </summary>
    private bool devicePaused;

    /// <summary>Whether the frame loop has a reason to leave the reader it is on.</summary>
    private bool CommandPending => Volatile.Read(ref requestedSeekTicks) >= 0
                                || Volatile.Read(ref requestedTrackId) != NoTrackRequested
                                || currentTrackRemoved;

    /// <summary>Lets a paused loop look at a request, without ending the pause.</summary>
    private void WakeIfPaused()
    {
        lock (pauseLock)
        {
            resumeSignal?.TrySetResult();
            resumeSignal = null;
        }
    }

    // =============================================================================================
    // CHANGING THE OUTPUT DEVICE WHILE AUDIO RUNS
    //
    // THE SINK DOES THE HARD PART, AND READING ITS CODE BEFORE WRITING THIS SAVED A WHOLE WRONG
    // IMPLEMENTATION. WasapiAudioOutput.SetDevice tears the endpoint down and reopens it through
    // the same path it uses for a device that was unplugged: it remembers whether the stream was
    // started or paused, carries its clock across so the reported position does not run backwards,
    // ramps in from silence rather than starting mid-waveform, and - the part that matters here -
    // reopens with THE SAME FORMAT or fails and puts the old endpoint back. So the queue does not
    // re-negotiate, does not re-Initialize and does not rebuild anything.
    //
    // WHICH MEANS THE CONVERSION CHAIN AND THE OVERLAP RING SURVIVE A DEVICE CHANGE, and that is a
    // correctness win rather than a saving: the chain's half filter of context and the ring's
    // withheld overlap are still valid audio in still the right format, so a device change in the
    // middle of a crossfade does not spoil the crossfade. Draining and rebuilding them "to be
    // safe" would reset the resampler's phase and put a discontinuity in a seam for no reason.
    //
    // WHAT DOES NOT SURVIVE IS WHAT THE OLD DEVICE STILL HELD: written, counted and never heard. An
    // output that says how much that was is given it again, from a copy of the last audio written,
    // so the new device goes on from the sample the old one stopped at. For one that does not say,
    // the position is sampled before the switch and the anchor rebased to it, since otherwise the
    // progress bar would jump by the difference between the two devices' buffers.
    //
    // AND THE OUTCOME IS REPORTED, because a device that would not open is the normal case - it
    // was unplugged between the user picking it and the loop acting - and a failed switch that
    // looks like a successful one is how a player ends up claiming to play through headphones that
    // are not there. SetDevice puts the old endpoint back on failure, so the audio is fine; what
    // is not fine is not saying so.
    // =============================================================================================

    private readonly object deviceLock = new();
    private string? requestedDeviceId;
    private bool deviceChangeRequested;

    /// <summary>Device switches that succeeded, for a gate to assert against.</summary>
    public int DeviceChanges { get; private set; }

    /// <summary>
    /// The device the queue last switched to, or null for the default or if it has never switched.
    /// </summary>
    public string? CurrentDeviceId { get; private set; }

    /// <summary>
    /// Raised after a device switch is attempted, with the id asked for and whether it worked.
    /// </summary>
    /// <remarks>
    /// Raised on the decode loop's thread, so a handler marshals to a UI rather than drawing from
    /// here. Raised on failure too: that is the case it exists for.
    /// </remarks>
    public event Action<string?, bool>? DeviceChanged;

    /// <summary>
    /// Asks for playback to move to another output device, at the next frame boundary.
    /// </summary>
    /// <param name="deviceId">
    /// The device, or null for the default as it is now. Null does nothing when that is where it is
    /// playing, so it can be passed whenever <see cref="AudioDeviceWatcher.Changed"/> is raised, which
    /// is how to follow the default: the queue does not watch for a new one itself.
    /// </param>
    /// <remarks>
    /// Records an intent like <see cref="Pause"/> and <see cref="SeekTo"/> do, and for the same
    /// reason: the switch tears the device down, and doing that from a caller's thread while the
    /// write path is re-offering a partly-accepted block is a race whose symptom is a glitch
    /// nobody can reproduce. The outcome arrives on <see cref="DeviceChanged"/>.
    /// </remarks>
    public void ChangeDevice(string? deviceId)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        if (deviceId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        lock (deviceLock)
        {
            requestedDeviceId = deviceId;
            deviceChangeRequested = true;
        }

        WakeIfPaused();
    }

    /// <summary>Carries out a requested device switch. Called between whole frames.</summary>
    private void HonourDeviceChange()
    {
        string? wanted;

        lock (deviceLock)
        {
            if (!deviceChangeRequested)
                return;

            wanted = requestedDeviceId;
            deviceChangeRequested = false;
        }

        if (sink is null || !sinkRunning)
        {
            // Nothing is open yet, so there is nothing to switch. Reported as a failure rather
            // than swallowed, because a caller that asked before playback started needs to know
            // its request did nothing.
            DeviceChanged?.Invoke(wanted, false);
            return;
        }

        // SAMPLED BEFORE THE TEARDOWN, the last moment it can be for an output that does not say
        // what it threw away.
        UpdatePosition();
        long heardTicks = Volatile.Read(ref positionTicks);

        bool changed = sink.SetDevice(wanted);

        if (changed)
        {
            CurrentDeviceId = wanted;
            DeviceChanges++;
        }

        // EITHER WAY, because a switch that failed has reopened the old device.
        if (sink.GetDiscardedMicroseconds() is { } discarded)
        {
            // Written again, and so not counted twice. The position goes on by itself.
            // Rounded up, since the microseconds were rounded down.
            long lost = ((discarded * deviceFormat.SampleRate) + 999_999) / 1_000_000;
            if (lost > 0)
            {
                unheard = recent?.Last((int)Math.Min(lost, int.MaxValue)) ?? [];
                deviceFrames -= unheard.Length / deviceFormat.ChannelCount;
                if (!devicePaused)
                    WriteUnheard(sink);
            }
        }
        else
        {
            // Rebased to where the audio was, so the position carries on from there instead of
            // jumping by the difference between the two devices' buffers.
            anchorTicks = heardTicks;
            anchorFrame = TrackFrameAt(deviceFrames);
        }

        UpdatePosition();

        DeviceChanged?.Invoke(wanted, changed);
    }

    /// <summary>A queue of the files at <paramref name="paths"/>, in that order.</summary>
    /// <remarks>
    /// The files are not looked at, here or in <see cref="Insert"/>: the caller may be a UI thread
    /// and the drive asleep, and a file may be back before its turn. One that is missing when its
    /// turn comes raises <see cref="TrackFailed"/>.
    /// </remarks>
    public TrackQueue(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        tracks = [];
        foreach (string path in paths)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path, nameof(paths));

            tracks.Add(new QueuedTrack(nextTrackId++, path));
        }

        if (tracks.Count == 0)
            throw new ArgumentException("A queue with no tracks has nothing to play.", nameof(paths));
    }

    /// <summary>Tracks in the queue.</summary>
    public int TrackCount
    {
        get { lock (queueLock) return tracks.Count; }
    }

    /// <summary>The queue as it stands, as a snapshot that no later edit changes.</summary>
    /// <remarks>
    /// A copy rather than a view, because a view of a list another thread is editing is an
    /// enumeration that throws at whatever moment the user happens to add a track.
    /// </remarks>
    public IReadOnlyList<QueuedTrack> Tracks
    {
        get { lock (queueLock) return [.. tracks]; }
    }

    /// <summary>Appends a track, and returns the id to refer to it by.</summary>
    /// <remarks>
    /// Safe during playback. Until the device has played the last of the final track, a track
    /// appended is played in the same run, joined to that one. After that it is left in the queue,
    /// as it is after a skip past the end.
    /// </remarks>
    public long Add(string path) => Insert(int.MaxValue, path);

    /// <summary>Inserts a track at <paramref name="index"/>, clamped to the queue's bounds.</summary>
    /// <remarks>
    /// An insert at or before the playing track moves the playing track along by one, so
    /// <see cref="playIndex"/> is pushed up to keep naming it. Getting that wrong would not fail;
    /// it would play the inserted track instead of finishing the current one.
    /// </remarks>
    public long Insert(int index, string path)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        lock (queueLock)
        {
            int at = Math.Clamp(index, 0, tracks.Count);
            var track = new QueuedTrack(nextTrackId++, path);
            tracks.Insert(at, track);
            Interlocked.Increment(ref queueVersion);

            // Not where nothing is playing at the index: past the last track, or where the playing
            // one has been removed. The new track is then the one that comes next.
            bool playingThere = !currentTrackRemoved && playIndex < tracks.Count - 1;
            if (at < playIndex || (at == playIndex && playingThere))
                playIndex++;

            if (playIndex < tracks.Count)
                trackAdded?.TrySetResult();

            return track.Id;
        }
    }

    /// <summary>
    /// Removes the track with <paramref name="id"/>. Returns false if the queue does not hold it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// REMOVING THE TRACK THAT IS PLAYING ENDS IT, which is the only reading of the request that
    /// is not a lie: leaving it playing after it has left the queue would mean the queue reports a
    /// track that is not in it, and silencing it instantly would cut the audio mid-buffer. It
    /// ends the way a skip ends - through the crossfade, if one is configured - and the index is
    /// left alone, because after the removal it already names whatever took the track's place.
    /// </para>
    /// <para>
    /// Removing the last remaining track is allowed and ends playback. A queue cannot be
    /// CONSTRUCTED empty, because a queue with nothing in it has nothing to play and saying so at
    /// construction is cheaper than a run that does nothing; emptying one that has already played
    /// is a different act with an obvious meaning.
    /// </para>
    /// </remarks>
    public bool Remove(long id)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);

        lock (queueLock)
        {
            int at = IndexOfIdLocked(id);
            if (at < 0)
                return false;

            tracks.RemoveAt(at);
            Interlocked.Increment(ref queueVersion);

            if (at < playIndex)
                playIndex--;
            else if (at == playIndex && id == CurrentTrackId && Volatile.Read(ref running) != 0)
                currentTrackRemoved = true;
        }

        WakeIfPaused();
        return true;
    }

    /// <summary>
    /// Moves the track with <paramref name="id"/> to <paramref name="index"/>. Returns false if
    /// the queue does not hold it.
    /// </summary>
    /// <remarks>
    /// The index is re-derived from <see cref="CurrentTrackId"/> afterwards rather than adjusted
    /// by arithmetic. A move is a remove and an insert whose interaction with the playing position
    /// has four cases and no obvious one; asking the list where the playing track ended up has
    /// one case and cannot be got wrong.
    /// </remarks>
    public bool MoveTo(long id, int index)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);

        lock (queueLock)
        {
            int from = IndexOfIdLocked(id);
            if (from < 0)
                return false;

            int to = Math.Clamp(index, 0, tracks.Count - 1);
            if (to == from)
                return true;

            bool ended = playIndex >= tracks.Count;
            QueuedTrack track = tracks[from];
            tracks.RemoveAt(from);
            tracks.Insert(to, track);
            Interlocked.Increment(ref queueVersion);

            int current = IndexOfIdLocked(CurrentTrackId);
            if (current >= 0 && !ended)
                playIndex = current;

            return true;
        }
    }

    /// <summary>
    /// Where playback goes when the playing track ends, which is past the last track when nothing
    /// follows. Call under the lock.
    /// </summary>
    /// <param name="requested">The target of a skip, or <see cref="NoTrackRequested"/>.</param>
    private int NextIndexLocked(long requested)
    {
        if (requested == EndOfQueueRequested)
            return tracks.Count;

        // A target that has been removed from the queue since the skip was asked for falls back to
        // carrying on, rather than ending playback: the listener asked to go somewhere, not to stop.
        // After a removal the index already names whatever took the removed track's place.
        int at = requested == NoTrackRequested ? -1 : IndexOfIdLocked(requested);
        if (at < 0)
            at = currentTrackRemoved ? playIndex : playIndex + 1;

        while (at < tracks.Count && passedOver.Contains(tracks[at].Id))
            at++;

        return at;
    }

    /// <summary>Tracks after the playing one that would not open, and have been reported.</summary>
    private readonly HashSet<long> passedOver = [];

    /// <summary>The index of the track with <paramref name="id"/>, or -1. Call under the lock.</summary>
    private int IndexOfIdLocked(long id)
    {
        for (int k = 0; k < tracks.Count; k++)
        {
            if (tracks[k].Id == id)
                return k;
        }

        return -1;
    }

    // =============================================================================================
    // SKIP, WHICH IS NOT A SEEK AND IS DELIBERATELY ITS OPPOSITE ABOUT THE AUDIO IN FLIGHT
    //
    // A seek throws away everything held: the ring, the chain's half filter and the device's buffer
    // are all the OLD position's audio, and playing them after the listener has asked to be
    // somewhere else is a stutter of the past. A skip keeps all of it. The track being left really
    // did just end, a frame earlier than the file says, and the overlap ring really does hold its
    // final seconds - so a skip goes out through the SAME end-of-track path a natural join uses,
    // which is what makes a skip crossfade. That is the entire content of this bullet: not a new
    // write path, but the recognition that a skip is an early ending rather than a jump.
    //
    // The two therefore cannot share a mechanism, and conflating them was the available mistake.
    // A skip implemented as "seek to zero in another track" would discard the outgoing track's
    // tail, and the symptom is a crossfade that is silent in its first half - which looks like a
    // crossfader bug and is not one.
    // =============================================================================================

    /// <summary>Ends the current track early and plays the one after it.</summary>
    /// <remarks>
    /// Crossfades when <see cref="Join"/> or <see cref="JoinLookup"/> says so, because the
    /// outgoing track's overlap is still in the ring and is still that track's ending. Skipping
    /// past the last track ends playback.
    /// </remarks>
    public void SkipToNext()
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);

        lock (queueLock)
        {
            // STEPPED FROM THE PENDING TARGET, NOT FROM THE PLAYING POSITION. Two quick presses
            // both arrive before the decode loop has acted on either, and `playIndex` has not
            // moved - so resolving both against it named the same track twice and the second
            // press did nothing. That is exactly how the button feels broken under an impatient
            // listener, and it is what the gate caught: three tracks played where two were asked
            // for.
            int at = PendingOrPlayingIndexLocked() + 1;
            RequestSkipLocked(at < tracks.Count ? tracks[at].Id : EndOfQueueRequested);
        }
    }

    /// <summary>Ends the current track early and plays the one before it.</summary>
    /// <remarks>
    /// At the first track this restarts it, which is what every player does and what a listener
    /// pressing the button twice expects. It restarts by playing the same track from the
    /// beginning, not by seeking - so it goes through the join, like any other skip.
    /// </remarks>
    public void SkipToPrevious()
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);

        lock (queueLock)
        {
            if (tracks.Count == 0)
                return;

            int at = Math.Max(0, PendingOrPlayingIndexLocked() - 1);
            RequestSkipLocked(tracks[at].Id);
        }
    }

    /// <summary>
    /// Ends the current track early and plays the track with <paramref name="id"/>. Returns false
    /// if the queue does not hold it.
    /// </summary>
    public bool SkipTo(long id) => SkipTo(id, TimeSpan.Zero);

    /// <summary>
    /// Ends the current track early and plays the track with <paramref name="id"/> from
    /// <paramref name="position"/>. Returns false if the queue does not hold it.
    /// </summary>
    /// <remarks>
    /// The position is within the track's trimmed region, as <see cref="SeekTo"/>'s is. One call
    /// rather than a skip and then a seek, because the seek would be for the track being left.
    /// </remarks>
    public bool SkipTo(long id, TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);

        lock (queueLock)
        {
            if (IndexOfIdLocked(id) < 0)
                return false;

            RequestSkipLocked(id, position);
            return true;
        }
    }

    /// <summary>A skip target meaning "nothing follows", which ends playback.</summary>
    private const long EndOfQueueRequested = -1;

    /// <summary>
    /// Where the next skip should step from: the target of a skip already pending, or the playing
    /// position when there is none.
    /// </summary>
    /// <remarks>
    /// A pending target that is no longer in the queue falls back to the playing position, which
    /// is the only place left to step from.
    /// </remarks>
    private int PendingOrPlayingIndexLocked()
    {
        long pending = Volatile.Read(ref requestedTrackId);

        if (pending != NoTrackRequested && pending != EndOfQueueRequested)
        {
            int at = IndexOfIdLocked(pending);
            if (at >= 0)
                return at;
        }

        // A skip already heading past the end stays past the end: stepping on from the playing
        // track would walk BACK into the queue the listener has just skipped out of.
        if (pending == EndOfQueueRequested)
            return tracks.Count;

        return playIndex;
    }

    private void RequestSkipLocked(long id, TimeSpan position = default)
    {
        startAtTrack = id;
        startAtTicks = Math.Max(0, position.Ticks);

        // A skip cancels a pending seek. Both are "play from somewhere else" and the later
        // instruction is the one the listener gave; applying the seek afterwards would land the
        // new track at the old track's requested position.
        Interlocked.Exchange(ref requestedSeekTicks, NoSeekRequested);
        Interlocked.Exchange(ref requestedTrackId, id);
        WakeIfPaused();
    }

    /// <summary>Frames per channel written for each PLAYING of a track, in the order played.</summary>
    /// <remarks>
    /// Play order, not queue order, and the two are the same only while nothing edits or skips.
    /// A track skipped away from contributes the frames it actually produced, and a track played
    /// twice - by a skip back to it - contributes an entry each time. Indexing this by a queue
    /// position is therefore wrong on a mutable queue, which is what <see cref="QueuedTrack.Id"/>
    /// exists for.
    /// </remarks>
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

    /// <summary>
    /// Supplies each track's trim, by path, or null to play every track whole.
    /// </summary>
    /// <remarks>
    /// A lookup the caller provides, for the same reason <see cref="ReplayGainLookup"/> is one: a
    /// library player holds this in its own catalogue, and a playback driver that read it out of
    /// the files would be deciding tag policy as well as playing audio. Returning null for a
    /// track plays that track whole, which is the right answer for a track nobody has trimmed and
    /// is not an error.
    /// </remarks>
    public Func<string, TrackTrim?>? TrimLookup { get; init; }

    /// <summary>Tracks a trim was actually applied to, for a gate to assert against.</summary>
    /// <remarks>
    /// Counted for the same reason <see cref="TracksLevelled"/> is: a lookup that is never
    /// consulted, or that is consulted and whose answer is dropped, produces audio
    /// indistinguishable from a queue with no trims configured at all.
    /// </remarks>
    public int TracksTrimmed { get; private set; }

    /// <summary>How one track is joined to the next, unless <see cref="JoinLookup"/> is set.</summary>
    public TrackJoin Join { get; init; } = TrackJoin.Gapless;

    /// <summary>
    /// How to join the first track to the second, or null to use <see cref="Join"/> for them all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a listener who crossfades and still wants the tracks of one album to run on. Asked on
    /// the decode thread when the first track ends, is skipped or is removed, so the second is
    /// whatever follows by then. It is asked once for a join, and again only if an edit or a skip
    /// changes the second track before the join is made. A track that will not open is passed over,
    /// so the question is about the one that will be heard. Not asked when nothing follows, when the
    /// queue is paused, or when the first track gave no audio.
    /// </para>
    /// <para>
    /// SETTING THIS HOLDS ONE OVERLAP BACK FROM THE DEVICE FOR EVERY TRACK, because which join it
    /// is to be is not known until the end. Where it turns out gapless, that audio is written out
    /// before the next track starts, and an edit that arrives meanwhile can still make it a
    /// crossfade over what is left. After a skip it is dropped instead, so that the old track stops
    /// at once, as it does in a queue that never crossfades.
    /// </para>
    /// </remarks>
    public Func<QueuedTrack, QueuedTrack, TrackJoin>? JoinLookup { get; init; }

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
    /// <see cref="TrackJoin.Crossfade"/> or <see cref="JoinLookup"/> is set. Everything older than one overlap goes to the sink;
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

    /// <summary>
    /// Processes every block in place immediately before the device sees it, or null for none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ONE INSERTION POINT, AT THE LAST MOMENT, which is the only place a stateful processor sees
    /// a continuous timeline in the device's own units. Everything is already settled by then:
    /// the conversion chain has resampled, the crossfader has mixed, the overlap ring has
    /// released what it was holding. What arrives is what the device is about to play, in the
    /// order it will be played, once.
    /// </para>
    /// <para>
    /// A CHAIN IS THE CALLER'S BUSINESS, NOT THIS CLASS'S. One delegate composes - a caller
    /// wanting an equaliser then a limiter writes a processor that calls both, in the order it
    /// means - and a list of processors inside here would add an ordering policy, a mutation
    /// story while audio runs, and a per-block enumeration, to buy nothing a lambda does not
    /// already do. The queue's business is that the audio reaches the hook exactly once and in
    /// the right order.
    /// </para>
    /// </remarks>
    public AudioDspProcessor? Dsp { get; init; }

    /// <summary>Frames per channel handed to <see cref="Dsp"/>, for a gate to assert against.</summary>
    /// <remarks>
    /// Counted because a hook that is never called is the project's recurring failure and looks
    /// exactly like one that works: silent, green, and with output indistinguishable from audio
    /// nothing processed. This figure against <see cref="FramesWritten"/> is the check, and at
    /// normal speed the two must be equal - every frame the device received, processed once.
    /// </remarks>
    public long DspFramesProcessed { get; private set; }

    /// <summary>Raised as each track begins, with its index and path.</summary>
    public event Action<int, string>? TrackStarted;

    /// <summary>
    /// Raised when a track could not be opened, stopped decoding part way, or held no audio.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ONE BAD FILE DOES NOT END THE QUEUE. It used to: the exception came out of
    /// <see cref="PlayAsync"/>, and since the track after the playing one is opened early, a
    /// damaged file stopped the music a whole track before its turn. The queue now plays what it
    /// can of the track, raises this and goes on to the next.
    /// </para>
    /// <para>
    /// Only when no track in the run gave any audio does <see cref="PlayAsync"/> throw, with the
    /// first failure. A device that will not take audio is not a track's fault and still throws.
    /// </para>
    /// <para>Raised on the decode loop's thread, like <see cref="TrackStarted"/>.</para>
    /// </remarks>
    public event Action<TrackFailure>? TrackFailed;

    /// <summary>How many tracks failed in this run.</summary>
    public int TracksFailed { get; private set; }

    private Exception? firstFailure;

    private void ReportFailure(in QueuedTrack track, Exception error)
    {
        TracksFailed++;
        firstFailure ??= error;
        TrackFailed?.Invoke(new TrackFailure(track.Id, track.Path, error));
    }

    /// <summary>
    /// Decodes every track in order into <paramref name="sink"/>.
    /// </summary>
    /// <remarks>
    /// The sink is initialised from the first track's format and started once. It is NOT stopped
    /// and restarted between tracks: a stop would drain whatever the device had queued, which is
    /// a gap by construction.
    /// </remarks>
    public Task PlayAsync(IAudioOutput sink, CancellationToken cancellationToken = default)
        => PlayFromAsync(sink, NoTrackRequested, TimeSpan.Zero, cancellationToken);

    /// <summary>
    /// Plays the queue from a given track, and from part way into it: how a player comes back to
    /// where the listener left it.
    /// </summary>
    /// <param name="sink">Where the audio goes.</param>
    /// <param name="trackId">The track to begin with. The ones before it stay in the queue.</param>
    /// <param name="position">Where in it to begin, within its trimmed region.</param>
    /// <param name="cancellationToken">Ends the run.</param>
    /// <remarks>
    /// Call <see cref="Pause"/> first to come back paused: the track is opened and announced and
    /// <see cref="Position"/> reports <paramref name="position"/>, with nothing sent to the device.
    /// </remarks>
    /// <exception cref="ArgumentException">The queue holds no track with that id.</exception>
    public Task PlayAsync(IAudioOutput sink, long trackId, TimeSpan position,
                          CancellationToken cancellationToken = default)
    {
        lock (queueLock)
        {
            if (IndexOfIdLocked(trackId) < 0)
                throw new ArgumentException($"The queue holds no track with id {trackId}.", nameof(trackId));
        }

        return PlayFromAsync(sink, trackId, position, cancellationToken);
    }

    private async Task PlayFromAsync(IAudioOutput sink, long trackId, TimeSpan position,
                                     CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        ArgumentNullException.ThrowIfNull(sink);

        // ONE RUN AT A TIME, REFUSED RATHER THAN INTERLEAVED. Every piece of the driver state is
        // on the instance now, and five pieces of it already were - the overlap ring and the
        // conversion buffer among them - so two runs would share an audio ring and corrupt each
        // other quietly. Interlocked rather than a lock because the check has to be atomic with
        // the claim, and a refusal names what to do instead.
        if (Interlocked.CompareExchange(ref running, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "This queue is already playing. A TrackQueue is one playback driver with one "
                + "position, one conversion chain and one overlap buffer, so a second concurrent "
                + "run would share them; use a second TrackQueue, or Pause and Resume this one.");
        }

        try
        {
            await RunAsync(sink, trackId, position, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref running, 0);
        }
    }

    /// <summary>
    /// The driver loop: decodes the queue into the sink, honouring whatever has been asked of it.
    /// </summary>
    /// <remarks>
    /// Separated from <see cref="PlayAsync"/> so that method is a thin wrapper - it claims the
    /// run, resets the counters and releases the claim - and so the loop itself can later be
    /// entered by something that is not a one-shot. Everything it works on is a field, which is
    /// what lets a command arriving on another thread change what it does next.
    /// </remarks>
    private async Task RunAsync(IAudioOutput sink, long firstTrackId, TimeSpan firstPosition,
                                CancellationToken cancellationToken)
    {
        framesPerTrack.Clear();
        FramesWritten = 0;
        FormatChanges = 0;
        SourceFormatChanges = 0;
        SinkFormat = null;
        TracksLevelled = 0;
        CrossfadeJoins = 0;
        DspFramesProcessed = 0;
        DeviceChanges = 0;
        TracksTrimmed = 0;
        sourceFrameLimit = -1;
        sourceFramesThisPass = 0;
        openedAtTicks = 0;
        trimStopTicks = -1;
        withheldStart = 0;
        withheldFrames = 0;
        // CurrentTrackIndex derives from CurrentTrackId, which is reset below.

        Volatile.Write(ref positionTicks, 0);
        Interlocked.Exchange(ref requestedSeekTicks, NoSeekRequested);
        anchorTicks = 0;
        anchorFrame = trackFrames = deviceFrames = 0;
        markCount = 0;
        tempo?.Reset();
        pauses = null;
        Volatile.Write(ref pausesLeftOut, 0);
        seekPending = false;
        currentTrackRemoved = false;
        TracksFailed = 0;
        firstFailure = null;
        devicePaused = false;
        CurrentTrackId = 0;
        Interlocked.Exchange(ref requestedTrackId, NoTrackRequested);

        lock (queueLock)
        {
            skippedPastEnd = false;
            playIndex = Math.Max(0, IndexOfIdLocked(firstTrackId));
            startAtTrack = firstTrackId;
            startAtTicks = Math.Max(0, firstPosition.Ticks);
        }

        this.sink = sink;
        runToken = cancellationToken;
        recent = null;
        unheard = [];
        normalizer = null;
        levelling = null;
        sourceFormat = default;
        deviceFormat = default;
        chain = null;
        sinkRunning = false;

        // Built once the sink format is known, because the overlap is measured in sink frames.
        crossfader = null;

        // The track after the one playing, opened early so its decoder is already running.
        next = null;

        try
        {
            // A WHILE RATHER THAN A FOR, BECAUSE A SEEK RE-ENTERS THE SAME TRACK. The index only
            // advances when a track genuinely ends; a seek breaks out of the frame loop, leaves
            // the index alone and comes back round with a start time. A for loop would have made
            // that an index fiddle at the bottom, which is the kind of thing that works until
            // somebody adds a second reason to continue.
            while (await AnotherTrackAsync(sink, cancellationToken).ConfigureAwait(false))
            {
                // ONE LOCK ACQUISITION PER PASS, TAKEN TOGETHER. The position and the list are
                // one fact, so reading the playing track, its id and the following path in
                // separate locks would let an edit land between them and produce a snapshot that
                // never existed - a path from before the edit with an index from after it.
                QueuedTrack current;
                long seekTo;
                long startAt = 0;

                lock (queueLock)
                {
                    // Removed again since it was seen.
                    if (playIndex >= tracks.Count)
                        continue;

                    current = tracks[playIndex];

                    // Published inside the lock, because CurrentTrackIndex is derived from it:
                    // set outside, a reader between the two would be told the index of the
                    // PREVIOUS track.
                    CurrentTrackId = current.Id;
                    currentTrackRemoved = false;

                    // Taken here rather than read twice, so a seek arriving during the open below
                    // is honoured on the next pass instead of being half-applied to this one. One
                    // meant for a track that has since ended is dropped.
                    seekTo = Interlocked.Exchange(ref requestedSeekTicks, NoSeekRequested);
                    if (requestedSeekTrack != current.Id)
                        seekTo = NoSeekRequested;

                    if (startAtTrack == current.Id && seekTo < 0)
                        startAt = startAtTicks;

                    // A skip asked for as the last track ended names the track now starting, and
                    // starting it is what was asked. Left pending it would start it twice.
                    if (Volatile.Read(ref requestedTrackId) == current.Id && seekTo < 0)
                        Interlocked.Exchange(ref requestedTrackId, NoTrackRequested);
                    if (Volatile.Read(ref requestedTrackId) == NoTrackRequested)
                        startAtTrack = NoTrackRequested;
                }

                bool afterSeek = seekTo >= 0;

                // THE LOOKAHEAD IS CHECKED BY PATH, AND MUST NOT BE USED AFTER A SEEK. It is a
                // decoder already running on whatever followed the playing track when the last
                // pass began, so a queue edit or a skip can leave it on the wrong file - and a
                // wrong lookahead is undetectable downstream, because its audio is a real track
                // decoded correctly at a plausible length. The path comparison cannot be fooled
                // by any sequence of edits; an invalidation flag would have to be set correctly
                // by every one of them. After a seek it is simply never the right reader: it is
                // the NEXT file, and using it would play the wrong track at the seek target and
                // look, in a frame count, exactly like a successful seek.
                // THE TRIM IS RESOLVED BEFORE THE READER IS OPENED, because the start point is
                // where the reader opens. A seek is measured WITHIN the trimmed region - that is
                // what a listener is shown - so the two add: the file position is the trim's
                // start plus the seek's offset.
                TrackTrim? trim = TrimLookup?.Invoke(current.Path);
                long trimStart = trim?.Start.Ticks ?? 0;
                trimStopTicks = trim?.Stop?.Ticks ?? -1;
                openedAtTicks = trimStart + (afterSeek ? seekTo : startAt);
                sourceFrameLimit = -1;
                sourceFramesThisPass = 0;

                if (trim is not null && !afterSeek)
                    TracksTrimmed++;

                // The lookahead was opened where its trim starts, so it serves a trimmed track too.
                // The file and the place in it are both checked, whatever has happened to the
                // queue since it was opened.
                TrackReader? reader = null;
                Exception? failure = null;

                if (!afterSeek && next is { } ready
                    && ready.Path == current.Path && ready.StartTicks == openedAtTicks)
                {
                    next = null;
                    try
                    {
                        reader = await ready.Reader.ConfigureAwait(false);
                    }
                    catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                    {
                        failure = error;
                    }
                }
                else
                {
                    // Not thrown away for a seek: it is still the track after this one.
                    if (!afterSeek)
                        DropLookahead();

                    try
                    {
                        reader = TrackReader.Open(current.Path, openedAtTicks, cancellationToken);
                    }
                    catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                    {
                        failure = error;
                    }
                }

                if (afterSeek)
                {
                    DiscardAudioBeforeSeek(sink);
                    anchorTicks = seekTo;
                    anchorFrame = trackFrames;
                    UpdatePosition();
                }
                else
                {
                    // THE POSITION IS RESET BEFORE THE EVENT FIRES, NOT AFTER. A
                    // TrackStarted handler reads the queue to draw a now-playing panel, so it
                    // reads Position - and with the reset after the invoke it was handed the
                    // PREVIOUS track's final position, which for a one-second track read as
                    // 1.0000s at the instant track two began. A gate caught it; nothing about
                    // the ordering looks wrong until something reads state from inside the
                    // notification that the state changed.
                    framesThisTrack = 0;
                    anchorTicks = startAt;
                    anchorFrame = trackFrames;
                    UpdatePosition();

                    if (reader is not null)
                        TrackStarted?.Invoke(CurrentTrackIndex, current.Path);
                    // The index is read fresh rather than cached from the pass's snapshot, so a
                    // handler is told where the track is now - an edit can have landed between
                    // the snapshot above and this line.
                }

                // Per track, because every track has its own gain. One normalizer is reused
                // rather than rebuilt: Process multiplies by a constant that SetReplayGainInfo
                // computes, so there is no filter state to carry and nothing to be gained by a
                // fresh instance.
                levelling = null;
                if (reader is not null && ReplayGainLookup is { } lookup && ReplayGainMode != ReplayGainMode.None)
                {
                    ReplayGainInfo? info = lookup(current.Path);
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
                            if (!afterSeek)
                                TracksLevelled++;
                        }
                    }
                }

                bool leftEarly = false;
                bool anyAudio = false;

                try
                {
                    await foreach (var frame in (reader?.Frames ?? NoFrames).ReadAllAsync(cancellationToken))
                    {
                        anyAudio = true;

                        // THE ONE PLACE PLAYBACK IS HELD, and it is here rather than inside the
                        // write path on purpose: a frame that has entered the conversion chain is
                        // half-converted, and a frame that has entered WriteAll may be
                        // half-accepted by the device. Holding between whole frames is what makes
                        // a pause lose no samples and leave the resampler phase alone.
                        await HonourPauseAsync(cancellationToken).ConfigureAwait(false);

                        // Before the seek and skip checks below, so a seek asked for at the same
                        // moment lands on the device the listener has just chosen rather than on
                        // the one they are leaving.
                        HonourDeviceChange();

                        // A SEEK IS NOTICED HERE AND ACTED ON OUTSIDE THE LOOP, for the same
                        // reason the pause is taken here: the reader being iterated is the thing
                        // a seek replaces, and it cannot be swapped from inside its own
                        // enumeration. The frame in hand is dropped on purpose - it is audio from
                        // before the seek, and writing it would put the old position's sound
                        // after the new position's had been asked for.
                        if (Volatile.Read(ref requestedSeekTicks) >= 0 && !currentTrackRemoved)
                        {
                            frame.Dispose();
                            seekPending = true;
                            leftEarly = true;
                            break;
                        }

                        // A SKIP LEAVES BY THE OTHER DOOR. It breaks the frame loop without
                        // setting seekPending, so the end-of-track work below runs: the chain's
                        // tail is drained and the ring is handed to the crossfader, because the
                        // track really has ended - early, but ended. The seek path above skips
                        // all of that on purpose, and routing a skip through it would discard the
                        // outgoing track's final overlap and make the crossfade silent in its
                        // first half.
                        if (Volatile.Read(ref requestedTrackId) != NoTrackRequested
                            || currentTrackRemoved)
                        {
                            frame.Dispose();
                            leftEarly = true;
                            break;
                        }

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
                            deviceFormat = preferred ?? frameFormat;

                            if (!sink.Initialize(deviceFormat))
                            {
                                // A preference is a preference, not a requirement.
                                if (preferred is null || !sink.Initialize(frameFormat))
                                {
                                    throw new InvalidOperationException(
                                        $"The sink refused {deviceFormat.SampleRate} Hz, " +
                                        $"{deviceFormat.ChannelCount} channel(s).");
                                }
                                deviceFormat = frameFormat;
                            }

                            sink.Start();

                            // Two seconds is more than any device holds.
                            recent = sink.GetDiscardedMicroseconds() is null ? null
                                : new RecentAudio(2 * deviceFormat.SampleRate * deviceFormat.ChannelCount,
                                                  deviceFormat.ChannelCount);
                            sourceFormat = frameFormat;
                            sinkRunning = true;

                            chain = BuildChainIfNeeded(frameFormat, deviceFormat);

                            // The overlap is a count of SINK frames, so the crossfader cannot be
                            // built before the device's format is settled. Building it from the
                            // first track's format instead would make a three-second crossfade
                            // 3.27 seconds long on a 48 kHz device fed 44.1 kHz files.
                            // However many tracks there are now: more may be added while this one plays.
                            if (Join == TrackJoin.Crossfade || JoinLookup is not null)
                            {
                                crossfader = new TrackCrossfader(
                                    deviceFormat.SampleRate, deviceFormat.ChannelCount,
                                    CrossfadeDuration.TotalSeconds)
                                {
                                    FadeOutCurve = CrossfadeOutCurve,
                                    FadeInCurve = CrossfadeInCurve
                                };

                                withheld = new float[crossfader.OverlapFrames
                                                     * deviceFormat.ChannelCount];
                            }
                        }
                        else if (frameFormat.SampleRate != sourceFormat.SampleRate ||
                                 frameFormat.ChannelCount != sourceFormat.ChannelCount)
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
                            sourceFormat = frameFormat;
                            SourceFormatChanges++;

                            // Null when the new track already matches the device, so its samples
                            // pass straight through.
                            chain = BuildChainIfNeeded(frameFormat, deviceFormat);
                        }

                        // THE STOP POINT, WORKED OUT ON THE FIRST FRAME because it needs the
                        // file's sample rate and nothing before this knows it. Exact integer
                        // arithmetic on ticks rather than a conversion through seconds, which is
                        // what keeps the cut on the same sample ffmpeg's -t puts it.
                        if (trimStopTicks >= 0 && sourceFrameLimit < 0)
                        {
                            long span = Math.Max(0, trimStopTicks - openedAtTicks);
                            sourceFrameLimit = span * frameFormat.SampleRate
                                             / TimeSpan.TicksPerSecond;
                        }

                        int take = frame.SampleCount;

                        if (sourceFrameLimit >= 0)
                        {
                            long left = sourceFrameLimit - sourceFramesThisPass;

                            if (left <= 0)
                            {
                                // The region is finished. Out through the normal end-of-track
                                // path, so the chain's tail is drained and the ring is handed to
                                // the crossfader: a TRIM END IS A TRACK END, and the audio just
                                // before the trim point is what the fade is made of.
                                frame.Dispose();
                                leftEarly = true;
                                break;
                            }

                            take = (int)Math.Min(take, left);
                        }

                        // Levelling first, on the decoded samples, before any conversion — the
                        // same order MediaPlayer uses, and for the same reason: the device's gain
                        // is the listener's volume slider and the two must not be the same knob.
                        levelling?.Process(frame.Samples.Span);

                        long produced = chain is null
                            ? WriteWholeFrame(sink, frame, frameFormat, crossfader, take)
                            : WriteThroughChain(sink, frame, chain, crossfader, take);

                        sourceFramesThisPass += take;

                        framesThisTrack += produced;

                        frame.Dispose();

                        // After the first block is with the device, so opening the next file never
                        // delays the start of this one.
                        KeepLookaheadCurrent(cancellationToken);
                    }

                    // NOT AFTER LEAVING EARLY. The decoder is then blocked on a full channel that
                    // nobody will read again, and it only finishes when the reader is disposed.
                    if (reader is not null && !leftEarly)
                    {
                        try
                        {
                            await reader.Completion.ConfigureAwait(false);

                            if (!anyAudio && !afterSeek && !cancellationToken.IsCancellationRequested)
                                failure = new InvalidDataException(startAt > 0 || trimStart > 0
                                    ? $"There is no audio at or after {TimeSpan.FromTicks(openedAtTicks)}."
                                    : "The file holds no audio that could be decoded.");
                        }
                        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                        {
                            failure = error;
                        }
                    }
                }
                finally
                {
                    reader?.Dispose();
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (failure is not null)
                    ReportFailure(current, failure);

                // A seek that arrived as the last frames went out is still a seek in this track.
                // Not in one that just failed, which would fail again at the same place.
                if (!leftEarly && failure is null)
                {
                    lock (queueLock)
                    {
                        seekPending = Volatile.Read(ref requestedSeekTicks) >= 0
                                      && requestedSeekTrack == current.Id
                                      && !currentTrackRemoved;
                    }
                }

                // ROUND AGAIN ON THE SAME TRACK, and before any of the end-of-track work below:
                // the ring's contents and the chain's tail are audio from before the seek, so
                // handing them to the crossfader as this track's ending would mix the old
                // position into the new one. DiscardAudioBeforeSeek drops them on the next pass.
                // The per-track frame count is NOT recorded here either, because the track has
                // not ended - it keeps accumulating across the seek, which is what makes
                // FramesWritten stay a count of frames that reached the sink.
                if (seekPending)
                {
                    seekPending = false;
                    continue;
                }

                // WHERE THE NEXT TRACK IS, resolved before the join rather than after it, because
                // whether to crossfade depends on there being something to crossfade INTO. A skip
                // names its target; otherwise it is the following position, read again under the
                // lock since the queue may have been edited while this track played.
                //
                // AND RESOLVED AGAIN BETWEEN THE PIECES OF A GAPLESS JOIN, which takes as long as the
                // overlap lasts to write out. The listener is still hearing this track, so a pause, a
                // seek, a skip or an edit made then is honoured as it is anywhere else in it.
                long requested = NoTrackRequested;
                long askedAbout = NoTrackRequested;
                TrackJoin join = Join;

                while (true)
                {
                    long newer = Interlocked.Exchange(ref requestedTrackId, NoTrackRequested);
                    if (newer != NoTrackRequested)
                        requested = newer;

                    QueuedTrack? incoming;
                    bool cut;

                    lock (queueLock)
                    {
                        int at = NextIndexLocked(requested);
                        incoming = at < tracks.Count ? tracks[at] : null;
                        cut = requested != NoTrackRequested || currentTrackRemoved;
                    }

                    // NOT WHILE PAUSED. A skip made then cannot fade out of audio the listener has
                    // already stopped, and a held device would refuse the chain's tail until the
                    // write gave up on it.
                    if (devicePaused)
                    {
                        DiscardAudioBeforeSeek(sink);
                        break;
                    }

                    // Nothing held means nothing left to decide: a gapless join that is finished,
                    // or a track that never gave any audio.
                    if (crossfader is null || withheldFrames == 0)
                        break;

                    // After the last track there is nothing to mix its ending into, so it is written
                    // out like a gapless one, and a track added meanwhile fades in over what is left.
                    if (incoming is { } following)
                    {
                        // OPENED BEFORE THE JOIN IS CHOSEN. A missing file between two tracks would
                        // otherwise be what a lookup was asked about, and one after the last track would
                        // have its ending fade out into nothing.
                        if (await OpenFailureAsync(following, cancellationToken).ConfigureAwait(false)
                            is { } unopened)
                        {
                            passedOver.Add(following.Id);
                            ReportFailure(following, unopened);
                            continue;
                        }

                        if (JoinLookup is { } joinLookup)
                        {
                            // Round again after asking, because the queue may have been edited while
                            // the host was thinking.
                            if (following.Id != askedAbout)
                            {
                                join = joinLookup(current, following);
                                askedAbout = following.Id;
                                continue;
                            }
                        }

                        if (join == TrackJoin.Crossfade)
                        {
                            // The track has ended, so whatever the ring still holds is its final overlap.
                            //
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
                                chain = BuildChainIfNeeded(sourceFormat, deviceFormat);
                            }

                            StoreWithheldTail(crossfader, deviceFormat);
                            break;
                        }

                        if (cut)
                        {
                            DropHeldAudio();
                            break;
                        }
                    }

                    await HonourPauseAsync(cancellationToken).ConfigureAwait(false);
                    HonourDeviceChange();

                    if (failure is null)
                    {
                        lock (queueLock)
                        {
                            seekPending = Volatile.Read(ref requestedSeekTicks) >= 0
                                          && requestedSeekTrack == current.Id
                                          && !currentTrackRemoved;
                        }

                        if (seekPending)
                            break;
                    }

                    if (devicePaused || (currentTrackRemoved && !cut)
                        || Volatile.Read(ref requestedTrackId) != NoTrackRequested)
                    {
                        continue;
                    }

                    // A fiftieth of a second at a time.
                    long released = EvictWithheld(sink, Math.Max(1, deviceFormat.SampleRate / 50),
                                                  deviceFormat);
                    framesThisTrack += released;
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (seekPending)
                {
                    seekPending = false;
                    continue;
                }

                // A track that never opened has no entry, so that the tail of the one before it is
                // credited to the one before it.
                if (reader is not null)
                    framesPerTrack.Add(framesThisTrack);
                FramesWritten += framesThisTrack;

                // Resolved once more, because an edit since the join moves the index and not the track.
                lock (queueLock)
                {
                    playIndex = NextIndexLocked(requested);
                    skippedPastEnd = requested == EndOfQueueRequested;
                    passedOver.Clear();
                    currentTrackRemoved = false;
                }
            }

            if (FramesWritten == 0 && withheldFrames == 0 && firstFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(firstFailure);
        }
        finally
        {
            // Where the listener was, before the device forgets it.
            UpdatePosition();

            // What is still held goes unheard. A run that played to its end has none, and after a
            // stop or a refused write the device is not to be handed three more seconds of audio.
            withheldFrames = 0;
            chain?.Dispose();
            chain = null;
            DropLookahead();

            if (sinkRunning)
            {
                sink.Flush();

                if (devicePaused)
                {
                    devicePaused = false;
                    sink.Resume();
                }
            }
        }
    }

    // ---- the end of the queue -------------------------------------------------------------------

    /// <summary>Completed by an edit that gives a run which has nothing left something to play.</summary>
    private TaskCompletionSource? trackAdded;

    /// <summary>Whether the listener skipped past the last track, which ends the run.</summary>
    private bool skippedPastEnd;

    private bool HasTrackToPlay
    {
        get { lock (queueLock) return playIndex < tracks.Count; }
    }

    /// <summary>
    /// Whether there is a track to play, which after the last one is not known until the device has
    /// played all it was given.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The run used to end when the last track was decoded. What the device still held was waited
    /// for, but a track added meanwhile was left, and the caller had to open the device again for
    /// it with a gap in the music.
    /// </para>
    /// <para>
    /// THE RESAMPLER'S TAIL IS NOT WRITTEN UNTIL HALF OF THAT TIME HAS GONE. A track added before
    /// then runs on through the same resampler, as in any gapless join. One added after it gets a
    /// fresh one, and still follows with nothing missing.
    /// </para>
    /// <para>
    /// A sink that states no latency is not buffering in real time and is not waited for.
    /// Cancelling ends the wait and nothing else, since everything has been played.
    /// </para>
    /// </remarks>
    private async Task<bool> AnotherTrackAsync(IAudioOutput sink, CancellationToken cancellationToken)
    {
        if (!skippedPastEnd && HasTrackToPlay)
            return true;

        if (!sinkRunning || devicePaused)
            return false;

        var latency = TimeSpan.FromMicroseconds(Math.Clamp(sink.GetLatencyMicroseconds(), 0, 2_000_000));

        if (await TrackAddedWithinAsync(latency / 2, cancellationToken).ConfigureAwait(false))
            return true;

        if (cancellationToken.IsCancellationRequested)
            return false;

        long before = deviceFrames;
        WriteLastTail(sink);
        TimeSpan left = latency / 2
                      + TimeSpan.FromSeconds((double)(deviceFrames - before) / deviceFormat.SampleRate);

        if (await TrackAddedWithinAsync(left < latency ? left : latency, cancellationToken).ConfigureAwait(false))
            return true;

        // A computed time can fall short of what the device had, and a timer can be early. One that
        // says what it holds is waited for until that is nothing, or it has stopped playing.
        if (recent is not null)
        {
            long held = sink.GetHeldMicroseconds();
            var sinceItFell = System.Diagnostics.Stopwatch.StartNew();

            while (held > 0 && sinceItFell.ElapsedMilliseconds < 100 && !cancellationToken.IsCancellationRequested)
            {
                var wait = TimeSpan.FromMicroseconds(Math.Clamp(held, 1000, 10_000));
                if (await TrackAddedWithinAsync(wait, cancellationToken).ConfigureAwait(false))
                    return true;

                long now = sink.GetHeldMicroseconds();
                if (now < held)
                    sinceItFell.Restart();
                held = now;
            }
        }

        return false;
    }

    /// <summary>
    /// Waits until there is a track to play, and returns false when there is none after
    /// <paramref name="time"/> or the listener has skipped past the end.
    /// </summary>
    private async Task<bool> TrackAddedWithinAsync(TimeSpan time, CancellationToken cancellationToken)
    {
        // Before the look, so that a track added after it has something to complete.
        Task added;
        lock (queueLock)
        {
            trackAdded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            added = trackAdded.Task;
            if (playIndex < tracks.Count && !skippedPastEnd)
                trackAdded.SetResult();
        }

        if (skippedPastEnd)
            added = Task.Delay(time, cancellationToken);

        if (time > TimeSpan.Zero)
        {
            await added.WaitAsync(time, cancellationToken)
                       .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        // Not one that a skip made since then has gone past.
        return !skippedPastEnd && !cancellationToken.IsCancellationRequested
            && Volatile.Read(ref requestedTrackId) != EndOfQueueRequested && HasTrackToPlay;
    }

    /// <summary>Writes what is held back for a next track, now that there is none.</summary>
    private void WriteLastTail(IAudioOutput sink)
    {
        long written = 0;

        // The resampler holds half a filter of context, so the last track ends short without
        // this — the same tail the player drains. It goes by way of the ring when there is one.
        if (chain is not null)
        {
            written += DrainChainTail(sink, chain, crossfader);
            chain.Dispose();
            chain = BuildChainIfNeeded(sourceFormat, deviceFormat);
        }

        written += FlushWithheld(sink, deviceFormat);

        // An ending stored for a crossfade into a track that then gave no audio. It fades out into
        // silence instead.
        if (crossfader is { HasOverlapData: true } && tailScratch is not null)
        {
            Array.Clear(tailScratch);
            crossfader.MixWithTrackStart(tailScratch);
            int frames = tailScratch.Length / deviceFormat.ChannelCount;
            WriteAll(sink, tailScratch, frames, deviceFormat, 0);
            written += frames;
        }

        DrainPauses(sink, deviceFormat);
        if (tempo is { HeldFrames: > 0 })
            WriteMarked(sink, tempo.Drain(), deviceFormat, trackFrames);

        FramesWritten += written;
        if (framesPerTrack.Count > 0)
            framesPerTrack[^1] += written;
    }

    // ---- the lookahead --------------------------------------------------------------------------

    /// <summary>What a track that would not open has to play.</summary>
    private static readonly ChannelReader<AudioFrame> NoFrames = CreateEmpty();

    private static ChannelReader<AudioFrame> CreateEmpty()
    {
        var empty = Channel.CreateBounded<AudioFrame>(1);
        empty.Writer.Complete();
        return empty.Reader;
    }

    /// <summary>A track being opened ahead of its turn, and what it was opened as.</summary>
    private sealed record Lookahead(string Path, long StartTicks, Task<TrackReader> Reader);

    /// <summary>Counts edits, so the frame loop can tell that the next track may have changed.</summary>
    private int queueVersion;

    private int lookaheadVersion = -1;
    private long lookaheadAfter;

    /// <summary>
    /// Opens whatever now follows the playing track, if that is not already open. Called once per
    /// frame, so it does nothing but two comparisons unless the queue has been edited or the track
    /// has changed.
    /// </summary>
    /// <remarks>
    /// OPENED ON ANOTHER THREAD. Opening reads headers from a disk that may be asleep, and this is
    /// the thread that feeds the device. A failure stays in the task until the track's turn comes,
    /// when it is reported against the track it belongs to.
    /// </remarks>
    private void KeepLookaheadCurrent(CancellationToken cancellationToken)
    {
        int version = Volatile.Read(ref queueVersion);
        if (version == lookaheadVersion && lookaheadAfter == CurrentTrackId)
            return;

        string? path;

        lock (queueLock)
            path = playIndex + 1 < tracks.Count ? tracks[playIndex + 1].Path : null;

        lookaheadVersion = version;
        lookaheadAfter = CurrentTrackId;

        long start = path is null ? 0 : TrimLookup?.Invoke(path)?.Start.Ticks ?? 0;

        if (next is { } open && open.Path == path && open.StartTicks == start)
            return;

        DropLookahead();
        lookaheadVersion = version;

        if (path is not null)
        {
            next = new Lookahead(path, start,
                Task.Run(() => TrackReader.Open(path, start, cancellationToken), cancellationToken));
        }
    }

    /// <summary>
    /// Waits for <paramref name="track"/> to be open as the lookahead, and returns why it would
    /// not, or null when it did.
    /// </summary>
    private async Task<Exception?> OpenFailureAsync(QueuedTrack track, CancellationToken cancellationToken)
    {
        long start = TrimLookup?.Invoke(track.Path)?.Start.Ticks ?? 0;

        if (next is not { } open || open.Path != track.Path || open.StartTicks != start)
        {
            DropLookahead();
            next = open = new Lookahead(track.Path, start,
                Task.Run(() => TrackReader.Open(track.Path, start, cancellationToken), cancellationToken));
        }

        try
        {
            await open.Reader.WaitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            DropLookahead();
            return error;
        }
    }

    private void DropLookahead()
    {
        // Disposed when it has opened, not waited for: the caller may be the audio thread. The
        // exception of one that failed is read so that it does not surface later as unobserved.
        next?.Reader.ContinueWith(
            static opened =>
            {
                if (opened.IsCompletedSuccessfully)
                    opened.Result.Dispose();
                else
                    _ = opened.Exception;
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        next = null;
        lookaheadVersion = -1;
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
                                   TrackCrossfader? crossfader, int maxSourceFrames)
    {
        // CAPPED IN SOURCE FRAMES, BEFORE THE CHAIN, which is what makes a trim's stop point land
        // on the sample the file names. Capping the chain's OUTPUT instead would be capping the
        // file's position rescaled and rounded, and a 44.1-to-48 kHz chain would put the cut a
        // sample or two out - invisible in a frame count and wrong in exactly the comparison
        // against ffmpeg's -t that gates this.
        int sourceFrames = Math.Min(frame.SampleCount, maxSourceFrames);
        if (sourceFrames <= 0)
            return 0;

        int channels = chain.DestinationFormat.ChannelCount;
        long upper = (long)sourceFrames * chain.DestinationFormat.SampleRate
                   / Math.Max(1, chain.SourceFormat.SampleRate) + 4096;
        int needed = (int)Math.Min(int.MaxValue, upper * channels);

        if (chainBuffer is null || chainBuffer.Length < needed)
            chainBuffer = new float[needed];

        int sourceChannels = chain.SourceFormat.ChannelCount;
        int sourceSamples = sourceFrames * sourceChannels;
        ReadOnlySpan<float> input = frame.Samples.Span;

        if (sourceSamples < input.Length)
            input = input[..sourceSamples];

        int produced = chain.Process(input, sourceFrames, chainBuffer);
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
    private long PushWithheld(IAudioOutput sink, Span<float> interleaved, int frames,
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
    private void WriteAll(IAudioOutput sink, Span<float> interleaved,
                          int frames, AudioFormat format, long pts)
    {
        TimeSpan? longest = LongestPause;
        if (pauses is not null && (pauses.Longest != longest || !SameShape(pausesFormat, format)))
        {
            DrainPauses(sink, pausesFormat);
            pauses = null;
        }

        if (pauses is null && longest is null && Speed == 1 && tempo is not { HeldFrames: > 0 })
        {
            trackFrames += frames;
            WriteToDevice(sink, interleaved, frames, format, pts);
            return;
        }

        if (pauses is null && longest is { } length)
        {
            pauses = new PauseShortener(format.SampleRate, format.ChannelCount, length);
            pausesFormat = format;
        }

        // In small blocks, so that a change of speed is not kept waiting by a long one.
        const int Block = 1024;
        for (int at = 0; at < frames; at += Block)
        {
            int taken = Math.Min(Block, frames - at);
            Span<float> part = interleaved.Slice(at * format.ChannelCount, taken * format.ChannelCount);
            trackFrames += taken;

            if (pauses is null)
            {
                WriteAtSpeed(sink, part, format, trackFrames);
                continue;
            }

            for (ReadOnlySpan<float> rest = part; !rest.IsEmpty;)
            {
                Span<float> piece = pauses.Process(ref rest, out long leftOut);
                LeaveOut(leftOut, format);
                WriteAtSpeed(sink, piece, format, trackFrames - rest.Length / format.ChannelCount - pauses.HeldFrames);
            }
        }
    }

    private static bool SameShape(in AudioFormat a, in AudioFormat b) =>
        a.SampleRate == b.SampleRate && a.ChannelCount == b.ChannelCount;

    private void DrainPauses(IAudioOutput sink, AudioFormat format)
    {
        if (pauses is not { HeldFrames: > 0 })
            return;

        Span<float> piece = pauses.Drain(out long leftOut);
        LeaveOut(leftOut, format);
        WriteAtSpeed(sink, piece, format, trackFrames);
    }

    private void LeaveOut(long frames, AudioFormat format)
    {
        if (frames == 0)
            return;

        MarkJump(frames);
        Volatile.Write(ref pausesLeftOut, pausesLeftOut + frames * TimeSpan.TicksPerSecond / format.SampleRate);
    }

    /// <summary>Writes a piece at the speed that is set.</summary>
    /// <param name="end">The frame of the tracks it ends at.</param>
    private void WriteAtSpeed(IAudioOutput sink, Span<float> interleaved, AudioFormat format, long end)
    {
        double wanted = Speed;
        if (wanted == 1)
        {
            if (tempo is { HeldFrames: > 0 })
                WriteMarked(sink, tempo.Drain(), format, end - interleaved.Length / format.ChannelCount);
            WriteMarked(sink, interleaved, format, end);
            return;
        }

        if (tempo is null || !SameShape(tempoFormat, format))
        {
            tempo = new SpeechTempo(format.SampleRate, format.ChannelCount);
            tempoFormat = format;
        }

        tempo.Speed = (float)wanted;
        Span<float> made = tempo.Process(interleaved);
        WriteMarked(sink, made, format, end - tempo.HeldFrames);
    }

    /// <summary>Writes samples that end at a frame of the tracks other than by counting them.</summary>
    private void WriteMarked(IAudioOutput sink, Span<float> interleaved, AudioFormat format, long end)
    {
        int frames = interleaved.Length / format.ChannelCount;
        if (frames == 0)
            return;

        long start = TrackFrameAt(deviceFrames);
        if (end - start != frames)
        {
            Mark(deviceFrames, start);
            Mark(deviceFrames + frames, end);
        }
        WriteToDevice(sink, interleaved, frames, format, 0);
    }

    private void WriteToDevice(IAudioOutput sink, Span<float> interleaved, int frames, AudioFormat format, long pts)
    {
        // THE DSP INSERTION POINT, AND THIS IS THE ONLY CALL TO IT. Applied here rather than at
        // one of the three callers because this is the one method every sample reaches, exactly
        // once, in the order it will be heard - a block that passes straight through, a block
        // evicted from the overlap ring and a block that has just been crossfaded all arrive
        // here and nowhere else in common. And applied BEFORE the retry loop below, because that
        // loop re-offers the same memory to a device that only took part of it: inside, a
        // processor would run again over the remainder.
        if (Dsp is not null && frames > 0)
        {
            Dsp(interleaved[..(frames * format.ChannelCount)], frames, format);
            DspFramesProcessed += frames;
        }

        WriteProcessed(sink, interleaved, frames, format, pts);
    }

    /// <summary>
    /// <see cref="WriteToDevice"/> without the hook, for audio that has been through it once already.
    /// </summary>
    private unsafe void WriteProcessed(IAudioOutput sink, ReadOnlySpan<float> interleaved, int frames,
                                       AudioFormat format, long pts)
    {
        fixed (float* samples = interleaved)
        {
            int remaining = frames;
            int refusals = 0;

            while (remaining > 0)
            {
                // Here as well as between frames, which can be long, and which the channel goes on
                // giving out after a cancel for as long as it has any.
                runToken.ThrowIfCancellationRequested();

                int offset = (frames - remaining) * format.ChannelCount;
                var buffer = new AudioBuffer((nint)(samples + offset), remaining, pts, format);

                int written = sink.Write(in buffer);
                remaining -= written;
                deviceFrames += written;
                UpdatePosition();

                if (written > 0)
                    recent?.Add(interleaved.Slice(offset, written * format.ChannelCount));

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

    /// <summary>Cancels the run in progress.</summary>
    private CancellationToken runToken;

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
                                 TrackCrossfader? crossfader, int maxSourceFrames)
    {
        var samples = frame.Samples.Span;
        int totalFrames = Math.Min(samples.Length / format.ChannelCount, maxSourceFrames);

        if (totalFrames <= 0)
            return 0;

        return Emit(sink, samples[..(totalFrames * format.ChannelCount)], totalFrames, format,
                    frame.Pts, crossfader);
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

        /// <summary>
        /// Opens a track, optionally from part way in.
        /// </summary>
        /// <remarks>
        /// A SEEK IS A RE-OPEN, because that is the only seek there is: DecodePipeline has no
        /// in-place seek and MediaPlayer - the one gated seeker in this project - does exactly
        /// this, disposing its pipeline and constructing a new one with StartTime set. Reusing
        /// that path rather than inventing one also inherits its fix for a container whose first
        /// timestamp is not zero, where a naive seek lands early by the stream start offset.
        /// </remarks>
        public static TrackReader Open(string path, long startTicks,
                                       CancellationToken cancellationToken)
        {
            var pipeline = DecodePipeline.Open(path, startTicks <= 0 ? null
                : new DecodePipelineOptions { StartTime = TimeSpan.FromTicks(startTicks) });
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task completion = pipeline.RunAsync(linked.Token);
            return new TrackReader(pipeline, linked, completion);
        }

        public void Dispose()
        {
            linked.Cancel();

            // Read, so that a decoder that fails after everyone has stopped listening does not
            // surface later as an unobserved exception.
            Completion.ContinueWith(static ended => _ = ended.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            pipeline.Dispose();
            linked.Dispose();
        }
    }
}
