// Codec vocabulary shared by the recording and streaming-output paths.
//
// These two enums used to live in TranscodingPipeline.cs, which is held out of the published
// package (Phase 9 Stage 0) because the pipeline around them never transcoded anything. They are
// here because StreamingOutput.cs needs them and ships: a type the shipping code depends on must
// not live inside a file that is held back, and the first attempt at that exclusion failed to
// build for exactly this reason. Found by Publish-Public.ps1 -Build, which builds the staged tree
// from outside the repository - the check that exists so "self-contained" is proven rather than
// assumed.

namespace MediaKernel.Core.Recording;

/// <summary>
/// Video codec options for a recording or streaming output.
/// </summary>
public enum VideoCodecType
{
    H264,
    H265,
    VP9,
    AV1,
    MJPEG,
    ProRes,
    DNxHD,
    Theora
}

/// <summary>
/// Audio codec options for a recording or streaming output.
/// </summary>
public enum AudioCodecType
{
    AAC,
    MP3,
    Opus,
    Vorbis,
    FLAC,
    AC3,
    EAC3,
    PCM
}
