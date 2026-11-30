// Translated from ffmpeg-master/libavcodec/opus/rc.c: the ENCODER half of OpusRangeCoder.
//
// ff_opus_rc_enc_init, ff_opus_rc_enc_cdf, ff_opus_rc_enc_log, ff_opus_rc_put_raw,
// ff_opus_rc_enc_uint, ff_opus_rc_enc_uint_step, ff_opus_rc_enc_uint_tri,
// ff_opus_rc_enc_laplace and ff_opus_rc_enc_end, with opus_rc_enc_update,
// opus_rc_enc_normalize and opus_rc_enc_carryout, which the C inlines into them.
//
// Nothing in the Opus encoder can be compared against FFmpeg until this exists: every stage
// above it writes through this and the packet it produces is the only thing to compare.

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace MediaKernel.Core.Codecs.Opus;

/// <summary>
/// The Opus range <b>encoder</b>: an arithmetic coder writing forward from the start of a
/// buffer, with CELT's raw bits written backward from the end of the same buffer.
/// </summary>
/// <remarks>
/// <para>
/// DIVERGENCE, recorded as the porting rules require. The C has <b>one</b>
/// <c>OpusRangeCoder</c> struct carrying both directions, with the encoder's fields in a block
/// commented <c>/* Encoder */</c>. This tree already has the decode direction as
/// <see cref="OpusRangeDecoder"/>, a <c>ref struct</c> over the packet it reads, so the encode
/// direction is its own type rather than half of a shared one. The fields below are still the
/// C's, in the C's declared order, and the arithmetic is unchanged.
/// </para>
/// <para>
/// <b>Two writers grow toward each other in one buffer.</b> The range-coded bytes advance from
/// <c>buf[0]</c> and CELT's raw bits advance <i>backward</i> from near the end, which is why
/// <see cref="PutRaw"/> writes big-endian words at a decreasing position and why the C asserts
/// <c>rng_cur &lt; rb.position</c> after every write. The packet is full when they meet; that
/// assertion is kept as an exception here, because the alternative is two streams silently
/// overwriting each other's bits.
/// </para>
/// </remarks>
public sealed class OpusRangeEncoder
{
    private const int RcBits = 32;
    private const int RcSym = 8;
    private const int RcCeil = (1 << RcSym) - 1;

    private const uint RcTop = 1u << 31;
    private const uint RcBot = RcTop >> RcSym;
    private const int RcShift = RcBits - RcSym - 1;

    /// <summary><c>OPUS_MAX_FRAME_SIZE</c>.</summary>
    public const int MaxFrameSize = 1275;

    // RawBitsContext, in the C's declared order. "position" is an index into Buf rather than a
    // pointer, because the two writers share one buffer and an index can be asserted against
    // the other one without unsafe code.
    private int rbPosition;
    private uint rbBytes;
    private uint rbCachelen;
    private uint rbCacheval;

    private uint range;
    private uint value;
    private uint totalBits;

    // The C's buf[OPUS_MAX_FRAME_SIZE + 12], with its comment: the twelve bytes of slack are
    // what let the raw-bits side write whole 32-bit words without a bounds check on every one.
    private readonly byte[] buf = new byte[MaxFrameSize + 12];
    private int rngCur;
    private int ext;
    private int rem;

    /// <summary><c>waste</c>: the encoder statistic <c>ff_opus_rc_enc_end</c> computes.</summary>
    public int Waste { get; private set; }

    /// <summary>
    /// How many times a byte has been held back awaiting a carry, since <see cref="Reset"/>.
    /// </summary>
    /// <remarks>
    /// Not FFmpeg's - a counter so the hardest path in an arithmetic coder can be ASSERTED as
    /// exercised rather than assumed. A negative control that disabled the hold entirely
    /// changed nothing across four random scripts and a four-hundred-symbol run, because none
    /// of them produced a 0xFF byte. It is one increment outside any loop body, in the branch
    /// that already returns early.
    /// </remarks>
    public int CarryHolds { get; private set; }

    /// <summary>Bits written so far, as the rate-control and psy stages read it.</summary>
    public uint TotalBits => totalBits;

    /// <summary>The live range, exposed for the cost estimates that read it.</summary>
    public uint Range => range;

    /// <summary>
    /// A saved coder state, for the encoder's trial-and-rollback cost measurement.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The C's <c>OPUS_RC_CHECKPOINT_SPAWN</c> declares a whole <c>OpusRangeCoder</c> on the
    /// stack and assigns it, and <c>OPUS_RC_CHECKPOINT_ROLLBACK</c> memcpys it back - so the
    /// saved state includes <b>the output buffer</b>, and anything written since the checkpoint
    /// is undone. A rollback that restored only the scalars would leave the bytes behind and
    /// the next write would land after them.
    /// </para>
    /// <para>
    /// Reusable on purpose: the psy model takes a checkpoint for every band it prices, and the
    /// buffer is 1,287 bytes, so allocating one per measurement would be a per-frame allocation
    /// in the hot path. The C pays the same copy; it just pays it on the stack.
    /// </para>
    /// </remarks>
    public sealed class Checkpoint
    {
        internal readonly byte[] Buf = new byte[MaxFrameSize + 12];
        internal int RbPosition, RngCur, Ext, Rem, Waste, CarryHolds;
        internal uint RbBytes, RbCachelen, RbCacheval, Range, Value, TotalBits;

        /// <summary><c>rc_rollback_bits</c>: the bit count when the checkpoint was taken.</summary>
        internal uint TellFracAtSave;

        /// <summary>Whether anything has been saved into this checkpoint yet.</summary>
        internal bool Valid;
    }

    /// <summary><c>OPUS_RC_CHECKPOINT_SPAWN</c> / <c>_UPDATE</c>: save the whole state.</summary>
    public void Save(Checkpoint c)
    {
        ArgumentNullException.ThrowIfNull(c);

        buf.CopyTo(c.Buf, 0);
        c.RbPosition = rbPosition;
        c.RbBytes = rbBytes;
        c.RbCachelen = rbCachelen;
        c.RbCacheval = rbCacheval;
        c.Range = range;
        c.Value = value;
        c.TotalBits = totalBits;
        c.RngCur = rngCur;
        c.Ext = ext;
        c.Rem = rem;
        c.Waste = Waste;
        c.CarryHolds = CarryHolds;
        c.TellFracAtSave = TellFrac();
        c.Valid = true;
    }

    /// <summary><c>OPUS_RC_CHECKPOINT_ROLLBACK</c>: put every field back.</summary>
    public void Restore(Checkpoint c)
    {
        ArgumentNullException.ThrowIfNull(c);

        if (!c.Valid)
        {
            throw new InvalidOperationException(
                "Nothing has been saved into this checkpoint, so restoring it would reset the "
                + "coder to zeros rather than to a previous state - which looks like a working "
                + "rollback and silently truncates the packet.");
        }

        c.Buf.CopyTo(buf, 0);
        rbPosition = c.RbPosition;
        rbBytes = c.RbBytes;
        rbCachelen = c.RbCachelen;
        rbCacheval = c.RbCacheval;
        range = c.Range;
        value = c.Value;
        totalBits = c.TotalBits;
        rngCur = c.RngCur;
        ext = c.Ext;
        rem = c.Rem;
        Waste = c.Waste;
        CarryHolds = c.CarryHolds;
    }

    /// <summary><c>OPUS_RC_CHECKPOINT_BITS</c>: bits written since the checkpoint.</summary>
    /// <remarks>
    /// This is the measurement the whole mechanism exists for: the encoder codes a band, asks
    /// how many bits that cost, and rolls back. It is in eighths of a bit, like
    /// <see cref="TellFrac"/>.
    /// </remarks>
    public uint BitsSince(Checkpoint c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return TellFrac() - c.TellFracAtSave;
    }

    /// <summary>
    /// <c>opus_rc_tell_frac</c>: bits consumed so far, in eighths of a bit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same function the decoder uses - in the C it is one <c>static av_always_inline</c>
    /// over the shared <c>OpusRangeCoder</c>, and it reads only <c>total_bits</c> and
    /// <c>range</c>, which both directions maintain. The band coder calls it twice around the
    /// theta coding and charges the difference against the band's budget, so the two directions
    /// MUST agree on it or they allocate different numbers of bits to the same band.
    /// </para>
    /// <para>
    /// The three-iteration loop is a fixed-point log: it squares the range to extract three
    /// more bits of precision below the integer bit count. Not an approximation to improve -
    /// the number it returns is part of the bitstream's bit accounting.
    /// </para>
    /// </remarks>
    public uint TellFrac()
    {
        uint tb = totalBits << 3;
        uint rcbuffer = (uint)System.Numerics.BitOperations.Log2(range) + 1;
        uint r = range >> (int)(rcbuffer - 16);

        for (int i = 0; i < 3; i++)
        {
            r = r * r >> 15;
            uint bit = r >> 16;
            rcbuffer = (rcbuffer << 1) | bit;
            r >>= (int)bit;
        }

        return tb - rcbuffer;
    }

    /// <summary><c>ff_opus_rc_enc_init</c>.</summary>
    /// <remarks>
    /// <b><c>rem</c> starts at -1 and that is load-bearing.</b> The carryout does
    /// <c>rng_cur += (rem >= 0)</c>, so the first byte it writes lands at <c>buf[0]</c> and
    /// does <i>not</i> advance the cursor - the slot is rewritten once the carry out of the
    /// following byte is known. Initialising it to 0 instead loses the first byte of every
    /// packet.
    /// </remarks>
    public void Reset()
    {
        value = 0;
        range = RcTop;
        totalBits = RcBits + 1;
        rem = -1;
        ext = 0;
        rngCur = 0;
        Waste = 0;
        CarryHolds = 0;

        // ff_opus_rc_dec_raw_init(rc, rc->buf + OPUS_MAX_FRAME_SIZE + 8, 0): EIGHT, not the
        // twelve the buffer is long, so the first backward 32-bit word stays inside it.
        RawInit(MaxFrameSize + 8, 0);
    }

    private void RawInit(int position, uint bytes)
    {
        rbPosition = position;
        rbBytes = bytes;
        rbCachelen = 0;
        rbCacheval = 0;
    }

    /// <summary><c>opus_rc_enc_carryout</c>: emit one byte, holding any carry back.</summary>
    /// <remarks>
    /// A byte of 0xFF cannot be emitted yet, because a carry into it would change it: the C
    /// counts those in <c>ext</c> and writes them as <c>mb</c> once the carry is known. That is
    /// the whole of the arithmetic coder's carry propagation and it is why the output cannot be
    /// produced strictly left to right.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CarryOut(int cbuf)
    {
        int cb = cbuf >> RcSym;
        int mb = (RcCeil + cb) & RcCeil;

        if (cbuf == RcCeil)
        {
            ext++;
            CarryHolds++;
            return;
        }

        buf[rngCur] = (byte)(rem + cb);
        rngCur += rem >= 0 ? 1 : 0;

        for (; ext > 0; ext--)
            buf[rngCur++] = (byte)mb;

        if (rngCur >= rbPosition)
        {
            throw new InvalidOperationException(
                $"The Opus range coder's two writers met: {rngCur} range byte(s) against a raw-bit "
                + $"position of {rbPosition}. The C asserts this rather than checking it, and "
                + "continuing would have the two streams overwrite each other's bits.");
        }

        rem = cbuf & RcCeil;    // Propagate
    }

    /// <summary><c>opus_rc_enc_normalize</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Normalize()
    {
        while (range <= RcBot)
        {
            CarryOut((int)(value >> RcShift));
            value = (value << RcSym) & (RcTop - 1);
            range <<= RcSym;
            totalBits += RcSym;
        }
    }

    /// <summary><c>opus_rc_enc_update</c>: the one hot function.</summary>
    /// <remarks>
    /// <paramref name="ptwo"/> says the total is a power of two, so the scale is a shift rather
    /// than a division. The C notes the whole function is inlined and hopes the branch folds
    /// away; here it is a plain parameter and the JIT sees a constant at every call site.
    ///
    /// <b>The branchless form is the C's, kept as written.</b> <c>cnd</c> is 0 or 1 and both
    /// arms of the range update are evaluated and multiplied, rather than selected with an
    /// <c>if</c>. The unsigned arithmetic wraps on purpose in the arm that is multiplied by
    /// zero, so rewriting it as a conditional is only safe if the dead arm cannot fault - which
    /// it cannot here, but the C's shape is what the port keeps.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Update(uint b, uint p, uint pTot, bool ptwo)
    {
        uint cnd = b != 0 ? 1u : 0u;
        uint rscaled = ptwo ? range >> Log2(pTot) : range / pTot;

        value += cnd * (range - rscaled * (pTot - b));
        range = (1 - cnd) * (range - rscaled * (pTot - p)) + cnd * rscaled * (p - b);
        Normalize();
    }

    /// <summary><c>ff_log2</c> for the power-of-two totals.</summary>
    private static int Log2(uint v) => 31 - System.Numerics.BitOperations.LeadingZeroCount(v);

    /// <summary><c>opus_ilog</c>.</summary>
    private static int Ilog(uint i) =>
        i != 0 ? 32 - System.Numerics.BitOperations.LeadingZeroCount(i) : 0;

    /// <summary><c>ff_opus_rc_enc_cdf</c>: one symbol against a cumulative distribution.</summary>
    public void EncodeCdf(int val, ReadOnlySpan<ushort> cdf) =>
        Update(val != 0 ? cdf[val] : 0u, cdf[val + 1], cdf[0], ptwo: true);

    /// <summary><c>ff_opus_rc_enc_log</c>: one bit at a fixed probability.</summary>
    public void EncodeLog(int val, uint bits)
    {
        bits = (1u << (int)bits) - 1;
        uint cnd = val != 0 ? 1u : 0u;
        Update(cnd * bits, bits + cnd, bits + 1, ptwo: true);
    }

    /// <summary><c>ff_opus_rc_put_raw</c>: 0 to 31 raw bits, written backward.</summary>
    public void PutRaw(uint val, uint count)
    {
        int toWrite = (int)Math.Min(32 - rbCachelen, count);

        totalBits += count;
        rbCacheval |= ZeroExtend(val, toWrite) << (int)rbCachelen;
        rbCachelen = (rbCachelen + (uint)toWrite) % 32;

        if (rbCachelen == 0 && count != 0)
        {
            // AV_WB32 at rb.position, then the position steps back a whole word.
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(rbPosition, 4), rbCacheval);
            rbBytes += 4;
            rbPosition -= 4;
            rbCachelen = count - (uint)toWrite;
            rbCacheval = ZeroExtend(val >> toWrite, (int)rbCachelen);

            if (rngCur >= rbPosition)
            {
                throw new InvalidOperationException(
                    $"The Opus range coder's two writers met while writing raw bits: {rngCur} "
                    + $"range byte(s) against a raw-bit position of {rbPosition}.");
            }
        }
    }

    /// <summary><c>av_zero_extend</c>: the low <paramref name="bits"/> of a value.</summary>
    /// <remarks>
    /// A shift of 32 is undefined in C and would be a no-op in C#, and <c>put_raw</c> reaches
    /// this with 32 whenever the cache is empty and a full word is being written - so the width
    /// is tested rather than shifted blindly.
    /// </remarks>
    private static uint ZeroExtend(uint v, int bits) =>
        bits >= 32 ? v : v & ((1u << bits) - 1);

    /// <summary><c>ff_opus_rc_enc_uint</c>: a uniformly distributed integer.</summary>
    public void EncodeUint(uint val, uint size)
    {
        int ps = Math.Max(Ilog(size - 1) - 8, 0);
        Update(val >> ps, (val >> ps) + 1, ((size - 1) >> ps) + 1, ptwo: false);
        PutRaw(val, (uint)ps);
    }

    /// <summary><c>ff_opus_rc_enc_uint_step</c>: the step distribution coarse energy uses.</summary>
    /// <remarks>
    /// The C's comment: a probability of 3 up to itheta 8192 and 1 after. The arithmetic folds
    /// that into one update with <c>a</c> as the branch, and is copied rather than unfolded.
    /// </remarks>
    public void EncodeUintStep(uint val, int k0)
    {
        uint a = val <= (uint)k0 ? 1u : 0u;
        uint b = 2 * a + 1;
        k0 = (k0 + 1) << 1;
        val = b * (val + (uint)k0) - 3 * a * (uint)k0;
        Update(val, val + b, ((uint)k0 << 1) - 1, ptwo: false);
    }

    /// <summary><c>ff_opus_rc_enc_uint_tri</c>: the triangular distribution.</summary>
    public void EncodeUintTri(uint k, int qn)
    {
        uint total = (uint)(((qn >> 1) + 1) * ((qn >> 1) + 1));
        uint low, symbol;

        if (k <= (uint)(qn >> 1))
        {
            low = k * (k + 1) >> 1;
            symbol = k + 1;
        }
        else
        {
            low = total - ((((uint)(qn + 1) - k) * ((uint)(qn + 2) - k)) >> 1);
            symbol = (uint)(qn + 1) - k;
        }

        Update(low, low + symbol, total, ptwo: false);
    }

    /// <summary><c>ff_opus_rc_enc_laplace</c>: the coarse-energy residual.</summary>
    /// <remarks>
    /// <b>It writes back through <paramref name="value"/>.</b> When the distribution runs out of
    /// probability mass the encoder cannot represent the value it was given, so it clamps and
    /// tells the caller what it actually coded - and the caller must use that, because the
    /// decoder will reconstruct the clamped value and the two sides would otherwise diverge.
    /// </remarks>
    public void EncodeLaplace(ref int value, uint symbol, int decay)
    {
        uint low = symbol;
        int i = 1;
        int val = Math.Abs(value);
        int pos = value > 0 ? 1 : 0;

        if (val == 0)
        {
            Update(0, symbol, 1 << 15, ptwo: true);
            return;
        }

        symbol = ((32768u - 32u - symbol) * (uint)(16384 - decay)) >> 15;

        for (; i < val && symbol != 0; i++)
        {
            low += (symbol << 1) + 2;
            symbol = (symbol * (uint)decay) >> 14;
        }

        if (symbol != 0)
        {
            low += ++symbol * (uint)pos;
        }
        else
        {
            uint distance = Math.Min((uint)(val - i),
                                     (((32768u - low) - (uint)(1 - pos)) >> 1) - 1u);
            low += (uint)pos + (distance << 1);
            symbol = Math.Min(1u, 32768 - low);

            // FFSIGN, not Math.Sign: FFSIGN(x) is (x > 0 ? 1 : -1), so it gives -1 for zero
            // where Math.Sign gives 0. Unreachable here because this branch is inside val != 0,
            // but the port should read as the C does rather than rely on that.
            value = (value > 0 ? 1 : -1) * ((int)distance + i);
        }

        Update(low, low + symbol, 1 << 15, ptwo: true);
    }

    /// <summary>
    /// <c>ff_opus_rc_enc_end</c>: flush the coder and lay both halves into the packet.
    /// </summary>
    /// <remarks>
    /// <b>The two halves can overlap, and the overlap is OR-ed rather than copied.</b> The range
    /// bytes end at <c>rng_bytes</c> and the raw bits start at <c>size - rb.bytes</c>; when the
    /// packet is tight those cross, and the bits that share a byte are combined. Copying instead
    /// of OR-ing loses whichever half is written second, which is the sort of fault that leaves
    /// most of a frame decoding correctly.
    /// </remarks>
    public void Finish(Span<byte> dst, int size)
    {
        int bits = RcBits - Ilog(range);
        uint mask = (RcTop - 1) >> bits;
        uint end = (value + mask) & ~mask;

        if ((end | mask) >= value + range)
        {
            bits++;
            mask >>= 1;
            end = (value + mask) & ~mask;
        }

        // Finish what's left.
        while (bits > 0)
        {
            CarryOut((int)(end >> RcShift));
            end = (end << RcSym) & (RcTop - 1);
            bits -= RcSym;
        }

        // Flush out anything left or marked.
        if (rem >= 0 || ext > 0)
            CarryOut(0);

        int rngBytes = rngCur;
        buf.AsSpan(0, rngBytes).CopyTo(dst);

        Waste = (size * 8) - (int)(rbBytes * 8 + rbCachelen) - (rngBytes * 8);

        // Put the rawbits part, if any.
        if (rbBytes != 0 || rbCachelen != 0)
        {
            PutRaw(0, 32 - rbCachelen);

            int rbSrc = MaxFrameSize + 12 - (int)rbBytes;
            int rbDst = Math.Max(size - (int)rbBytes, 0);
            int lap = rngBytes - rbDst;

            for (int i = 0; i < lap; i++)
                dst[rbDst + i] |= buf[rbSrc + i];

            int rest = Math.Max((int)rbBytes - lap, 0);
            if (rest > 0)
                buf.AsSpan(rbSrc + lap, rest).CopyTo(dst[(rbDst + lap)..]);
        }
    }
}
