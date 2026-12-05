using System;
using System.Buffers.Binary;
using ZstdSharp;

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
        /// Reads what <paramref name="bytes"/> hold without decompressing them: whether they start with a zstd frame
        /// (not a skippable one), whether its header parses, the content size it declares, and whether that one frame
        /// spans every byte. Never throws and allocates nothing.
        /// </summary>
        public static unsafe ZstdFrameInfo Inspect(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic)
                return default;

            fixed (byte* source = bytes)
            {
                ulong contentSize = ZstdSharp.Unsafe.Methods.ZSTD_getFrameContentSize(source, (nuint)bytes.Length);
                if (contentSize == ContentSizeError)
                    return new ZstdFrameInfo(isFrame: true, headerIsValid: false, declaresContentSize: false, contentSize: 0, isExactlyOneFrame: false);

                nuint frameSize = ZstdSharp.Unsafe.Methods.ZSTD_findFrameCompressedSize(source, (nuint)bytes.Length);
                bool exactlyOne = !ZstdSharp.Unsafe.Methods.ZSTD_isError(frameSize) && frameSize == (nuint)bytes.Length;
                bool declared = contentSize != ContentSizeUnknown;

                return new ZstdFrameInfo(isFrame: true, headerIsValid: true, declaresContentSize: declared,
                    contentSize: declared ? contentSize : 0, isExactlyOneFrame: exactlyOne);
            }
        }

        /// <summary>
        /// Decompresses <paramref name="frame"/> into <paramref name="destination"/>, never writing past its end, and
        /// reports how it went. Only a <see cref="ZstdException"/> is caught (into <see cref="ZstdDecompressResult.Error"/>);
        /// anything else propagates. Call it on bytes <see cref="Inspect"/> has accepted.
        /// </summary>
        public static ZstdDecompressResult Decompress(ReadOnlySpan<byte> frame, Span<byte> destination)
        {
            int written;

            try
            {
                using var decompressor = new Decompressor();
                written = decompressor.Unwrap(frame, destination);
            }
            catch (ZstdException ex)
            {
                var status = ex.Code == ZstdSharp.Unsafe.ZSTD_ErrorCode.ZSTD_error_dstSize_tooSmall
                    ? ZstdDecompressStatus.DestinationTooSmall
                    : ZstdDecompressStatus.Corrupt;
                return new ZstdDecompressResult(status, 0, ex);
            }

            return new ZstdDecompressResult(
                written == destination.Length ? ZstdDecompressStatus.DestinationFilled : ZstdDecompressStatus.DestinationNotFilled,
                written, null);
        }
    }

    /// <summary>What <see cref="ZstdFrame.Inspect"/> found. The default value describes bytes that are not a zstd frame.</summary>
    public readonly struct ZstdFrameInfo
    {
        internal ZstdFrameInfo(bool isFrame, bool headerIsValid, bool declaresContentSize, ulong contentSize, bool isExactlyOneFrame)
        {
            IsFrame = isFrame;
            HeaderIsValid = headerIsValid;
            DeclaresContentSize = declaresContentSize;
            ContentSize = contentSize;
            IsExactlyOneFrame = isExactlyOneFrame;
        }

        /// <summary>The bytes are at least 4 long and start with <see cref="ZstdFrame.Magic"/> (a skippable frame does not).</summary>
        public bool IsFrame { get; }

        /// <summary>The frame header parses (it is complete and its reserved bits are clear). False when <see cref="IsFrame"/> is false.</summary>
        public bool HeaderIsValid { get; }

        /// <summary>The frame header declares the content size. False when the header does not parse.</summary>
        public bool DeclaresContentSize { get; }

        /// <summary>The declared content size, which may be 0; 0 when <see cref="DeclaresContentSize"/> is false.</summary>
        public ulong ContentSize { get; }

        /// <summary>The frame's block headers end exactly at the last byte: the bytes are one frame, nothing more or less. False when the header does not parse.</summary>
        public bool IsExactlyOneFrame { get; }
    }

    /// <summary>How <see cref="ZstdFrame.Decompress"/> went.</summary>
    public enum ZstdDecompressStatus
    {
        /// <summary>The frame decompressed to exactly the destination's length.</summary>
        DestinationFilled,

        /// <summary>The frame decompressed to fewer bytes than the destination holds (<see cref="ZstdDecompressResult.Written"/> says how many).</summary>
        DestinationNotFilled,

        /// <summary>The frame holds more than the destination: zstd stopped at its end (the zstd error dstSize_tooSmall).</summary>
        DestinationTooSmall,

        /// <summary>Any other zstd error: the frame is corrupt, or its header or checksum is wrong.</summary>
        Corrupt,
    }

    /// <summary>The outcome of <see cref="ZstdFrame.Decompress"/>.</summary>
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
