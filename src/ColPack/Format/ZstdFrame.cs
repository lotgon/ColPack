using System;
using System.Buffers.Binary;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace ColPack.Format
{
    /// <summary>
    /// Checks that bytes are exactly one zstd frame and decompresses such a frame into a buffer the caller sized.
    /// Both report what they found instead of throwing, so every format that stores a zstd frame refuses bad bytes with
    /// its own exception type, error codes and messages, in its own order. Stateless: safe to call from any thread.
    /// </summary>
    /// <remarks>
    /// A format that reads a frame should check <see cref="Inspect"/> before it allocates anything for the content: the
    /// check reads the frame header and walks the block headers only, so a corrupt or hostile length is refused first.
    /// </remarks>
    public static class ZstdFrame
    {
        /// <summary>The magic number of a zstd frame, little-endian at its first byte. Skippable frames have others.</summary>
        public const uint Magic = 0xFD2FB528;

        private const ulong ContentSizeUnknown = ulong.MaxValue;
        private const ulong ContentSizeError = ulong.MaxValue - 1;

        /// <summary>
        /// Reads what <paramref name="bytes"/> hold without decompressing them: how zstd reads their frame header (see
        /// <see cref="ZstdFrameInfo.HeaderStatus"/>), whether they start with a zstd frame (not a skippable one), the
        /// content size and the window it declares, and whether that one frame spans every byte. Never throws and
        /// allocates nothing.
        /// </summary>
        public static unsafe ZstdFrameInfo Inspect(ReadOnlySpan<byte> bytes)
        {
            bool isFrame = bytes.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == Magic;

            fixed (byte* source = bytes)
            {
                ZSTD_frameHeader header;
                nuint headerResult = Methods.ZSTD_getFrameHeader(&header, source, (nuint)bytes.Length);

                ZstdFrameHeaderStatus status =
                    Methods.ZSTD_isError(headerResult) ? ZstdFrameHeaderStatus.Invalid
                    : headerResult != 0 ? ZstdFrameHeaderStatus.Incomplete
                    : header.frameType == ZSTD_frameType_e.ZSTD_skippableFrame ? ZstdFrameHeaderStatus.Skippable
                    : ZstdFrameHeaderStatus.Complete;

                if (status != ZstdFrameHeaderStatus.Complete)
                    return new ZstdFrameInfo(status, isFrame, headerIsValid: false, declaresContentSize: false, contentSize: 0,
                        windowSize: 0, isExactlyOneFrame: false);

                // A complete header of a zstd frame: it starts with the magic, so isFrame holds. A declared content size
                // of 2^64-2 is the value ZSTD_getFrameContentSize reserves for an error, and HeaderIsValid has always
                // reported it as a header that does not parse; it stays so, so every format refuses it as before.
                nuint frameSize = Methods.ZSTD_findFrameCompressedSize(source, (nuint)bytes.Length);
                bool exactlyOne = !Methods.ZSTD_isError(frameSize) && frameSize == (nuint)bytes.Length;
                bool declared = header.frameContentSize != ContentSizeUnknown;

                return new ZstdFrameInfo(status, isFrame, headerIsValid: header.frameContentSize != ContentSizeError,
                    declaresContentSize: declared, contentSize: declared ? header.frameContentSize : 0,
                    windowSize: header.windowSize, isExactlyOneFrame: exactlyOne);
            }
        }

        /// <summary>
        /// Decompresses <paramref name="frame"/> into <paramref name="destination"/>, never writing past its end, and
        /// reports how it went. Only a <see cref="ZstdException"/> is caught (into <see cref="ZstdDecompressResult.Error"/>);
        /// anything else propagates. Call it on bytes <see cref="Inspect"/> has accepted.
        /// </summary>
        public static ZstdDecompressResult Decompress(ReadOnlySpan<byte> frame, Span<byte> destination) =>
            Decompress(frame, destination, maxWindowLog: null);

        /// <summary>
        /// <see cref="Decompress(ReadOnlySpan{byte}, Span{byte})"/> with the decoder's window limited to
        /// 2^<paramref name="maxWindowLog"/> (zstd's <c>ZSTD_d_windowLogMax</c>). A log outside zstd's bounds is reported
        /// as <see cref="ZstdDecompressStatus.Corrupt"/> with zstd's error, like any other failure. The limit does not
        /// refuse a frame that asks for a larger window: zstd's one-pass decoder uses the destination as its window and
        /// allocates none. A format that must refuse a frame by its window checks <see cref="ZstdFrameInfo.WindowSize"/>.
        /// </summary>
        public static ZstdDecompressResult Decompress(ReadOnlySpan<byte> frame, Span<byte> destination, int maxWindowLog) =>
            Decompress(frame, destination, (int?)maxWindowLog);

        private static ZstdDecompressResult Decompress(ReadOnlySpan<byte> frame, Span<byte> destination, int? maxWindowLog)
        {
            int written;

            try
            {
                using var decompressor = new Decompressor();

                if (maxWindowLog is int log)
                    decompressor.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, log);

                written = decompressor.Unwrap(frame, destination);
            }
            catch (ZstdException ex)
            {
                var status = ex.Code == ZSTD_ErrorCode.ZSTD_error_dstSize_tooSmall
                    ? ZstdDecompressStatus.DestinationTooSmall
                    : ZstdDecompressStatus.Corrupt;
                return new ZstdDecompressResult(status, 0, ex);
            }

            return new ZstdDecompressResult(
                written == destination.Length ? ZstdDecompressStatus.DestinationFilled : ZstdDecompressStatus.DestinationNotFilled,
                written, null);
        }
    }

    /// <summary>How zstd's <c>ZSTD_getFrameHeader</c> reads the first bytes of <see cref="ZstdFrame.Inspect"/>'s input.</summary>
    public enum ZstdFrameHeaderStatus
    {
        /// <summary>zstd refuses them as a frame header: an unknown magic number (or the first bytes of one), reserved bits set, or a window larger than zstd decodes at all.</summary>
        Invalid,

        /// <summary>They end before the header does: empty bytes, the first bytes of a known magic number, or a header cut short.</summary>
        Incomplete,

        /// <summary>A complete header of a skippable frame: not a zstd frame.</summary>
        Skippable,

        /// <summary>A complete header of a zstd frame.</summary>
        Complete,
    }

    /// <summary>What <see cref="ZstdFrame.Inspect"/> found. The default value describes bytes that are not a zstd frame.</summary>
    public readonly struct ZstdFrameInfo
    {
        internal ZstdFrameInfo(ZstdFrameHeaderStatus headerStatus, bool isFrame, bool headerIsValid, bool declaresContentSize,
            ulong contentSize, ulong windowSize, bool isExactlyOneFrame)
        {
            HeaderStatus = headerStatus;
            IsFrame = isFrame;
            HeaderIsValid = headerIsValid;
            DeclaresContentSize = declaresContentSize;
            ContentSize = contentSize;
            WindowSize = windowSize;
            IsExactlyOneFrame = isExactlyOneFrame;
        }

        /// <summary>How zstd reads the frame header, the first thing to check for a format that tells these cases apart. <see cref="ZstdFrameHeaderStatus.Invalid"/> in the default value.</summary>
        public ZstdFrameHeaderStatus HeaderStatus { get; }

        /// <summary>The bytes are at least 4 long and start with <see cref="ZstdFrame.Magic"/> (a skippable frame does not).</summary>
        public bool IsFrame { get; }

        /// <summary>
        /// The frame header parses (<see cref="HeaderStatus"/> is <see cref="ZstdFrameHeaderStatus.Complete"/>) and does
        /// not declare a content size of 2^64-2, the value zstd's <c>ZSTD_getFrameContentSize</c> reserves for an error.
        /// False when <see cref="IsFrame"/> is false.
        /// </summary>
        public bool HeaderIsValid { get; }

        /// <summary>The frame header declares the content size. False unless <see cref="HeaderStatus"/> is <see cref="ZstdFrameHeaderStatus.Complete"/>.</summary>
        public bool DeclaresContentSize { get; }

        /// <summary>The declared content size, which may be 0; 0 when <see cref="DeclaresContentSize"/> is false.</summary>
        public ulong ContentSize { get; }

        /// <summary>The window the frame asks for, in bytes (for a single-segment frame its content size); 0 unless <see cref="HeaderStatus"/> is <see cref="ZstdFrameHeaderStatus.Complete"/>.</summary>
        public ulong WindowSize { get; }

        /// <summary>The frame's block headers end exactly at the last byte: the bytes are one frame, nothing more or less. False unless <see cref="HeaderStatus"/> is <see cref="ZstdFrameHeaderStatus.Complete"/>.</summary>
        public bool IsExactlyOneFrame { get; }
    }

    /// <summary>How <see cref="ZstdFrame.Decompress(ReadOnlySpan{byte}, Span{byte})"/> went.</summary>
    public enum ZstdDecompressStatus
    {
        /// <summary>The frame decompressed to exactly the destination's length.</summary>
        DestinationFilled,

        /// <summary>The frame decompressed to fewer bytes than the destination holds (<see cref="ZstdDecompressResult.Written"/> says how many).</summary>
        DestinationNotFilled,

        /// <summary>The frame holds more than the destination: zstd stopped at its end (the zstd error dstSize_tooSmall).</summary>
        DestinationTooSmall,

        /// <summary>Any other zstd error: the frame is corrupt, or its header or checksum is wrong (or a window log out of zstd's bounds was given).</summary>
        Corrupt,
    }

    /// <summary>The outcome of <see cref="ZstdFrame.Decompress(ReadOnlySpan{byte}, Span{byte})"/>.</summary>
    public readonly struct ZstdDecompressResult
    {
        internal ZstdDecompressResult(ZstdDecompressStatus status, int written, Exception error)
        {
            Status = status;
            Written = written;
            Error = error;
        }

        public ZstdDecompressStatus Status { get; }

        /// <summary>The bytes written into the destination; 0 when <see cref="Error"/> is set.</summary>
        public int Written { get; }

        /// <summary>The zstd exception, for <see cref="ZstdDecompressStatus.DestinationTooSmall"/> and <see cref="ZstdDecompressStatus.Corrupt"/>; otherwise null.</summary>
        public Exception Error { get; }
    }
}
