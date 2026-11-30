// The compile-time direction flag that several Opus functions take.
//
// FFmpeg writes quant_band_template and ff_celt_bitalloc once each, with a trailing
// "const int quant" or "int encode", and relies on the compiler folding the dead side away.
// The translation patterns' rule for that shape is a generic over a struct with static
// abstract members, so the JIT specialises per type argument and there is still one copy of
// the algorithm.
//
// This lives in its own file because more than one of those functions needs it: the band
// quantiser in CeltPvq and the bit allocator in CeltDecoder. A copy per file would be two
// names for the same idea.

namespace MediaKernel.Core.Codecs.Opus;

/// <summary>
/// Which direction a direction-generic Opus function runs in.
/// </summary>
/// <remarks>
/// <para>
/// The C's flag is <c>const int</c> so that <c>if (encode)</c> folds at compile time. A
/// <c>static abstract</c> property on a struct type argument does the same here: the JIT
/// specialises the method body per type, so the untaken branch is not merely cheap but absent.
/// </para>
/// <para>
/// <b>Do not hand-expand into two copies.</b> That is the translation patterns' explicit rule
/// for this shape, and the reason is maintenance rather than size: the next person to fix a
/// bug in a band quantiser would have to find both of them.
/// </para>
/// </remarks>
internal interface IOpusCodeDirection
{
    /// <summary>
    /// The C's <c>encode</c> / <c>quant</c> parameter: true when writing a bitstream.
    /// </summary>
    static abstract bool Encode { get; }
}

/// <summary>Reading a bitstream - the C's instantiation with the flag at 0.</summary>
internal readonly struct OpusDecodeDirection : IOpusCodeDirection
{
    public static bool Encode => false;
}

/// <summary>Writing a bitstream - the C's instantiation with the flag at 1.</summary>
internal readonly struct OpusEncodeDirection : IOpusCodeDirection
{
    public static bool Encode => true;
}
