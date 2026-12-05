using ColPack.Format;
using Xunit;
using ZstdSharp;

namespace ColPack.Tests
{
    /// <summary>
    /// <see cref="ZstdFrame"/>: every way bytes can fail to be exactly one zstd frame, and every outcome of decompressing
    /// one into a buffer of a given size.
    /// </summary>
    public class ZstdFrameTests
    {
        private static readonly byte[] Content = MakeContent(10_000);


        [Fact]
        public void A_frame_round_trips_and_declares_its_content_size()
        {
            var frame = Compress(Content, contentSize: true);

            var info = ZstdFrame.Inspect(frame);
            Assert.True(info.IsFrame);
            Assert.True(info.HeaderIsValid);
            Assert.True(info.DeclaresContentSize);
            Assert.Equal((ulong)Content.Length, info.ContentSize);
            Assert.True(info.IsExactlyOneFrame);

            var destination = new byte[Content.Length];
            var result = ZstdFrame.Decompress(frame, destination);
            Assert.Equal(ZstdDecompressStatus.DestinationFilled, result.Status);
            Assert.Equal(Content.Length, result.Written);
            Assert.Null(result.Error);
            Assert.Equal(Content, destination);
        }

        [Fact]
        public void A_hand_written_frame_with_one_raw_block_is_exactly_one_frame()
        {
            var info = ZstdFrame.Inspect(RawFrame(declaredSize: 5, payload: [1, 2, 3, 4, 5]));

            Assert.True(info.IsFrame && info.HeaderIsValid && info.DeclaresContentSize && info.IsExactlyOneFrame);
            Assert.Equal(5UL, info.ContentSize);
        }

        [Theory]
        [InlineData(new byte[0])]
        [InlineData(new byte[] { 0x28, 0xB5, 0x2F })]                    // the magic cut short
        [InlineData(new byte[] { 0x29, 0xB5, 0x2F, 0xFD, 0x20, 0x00 })]  // one bit off the magic
        [InlineData(new byte[] { 0x50, 0x2A, 0x4D, 0x18, 0x00, 0x00, 0x00, 0x00 })] // an empty skippable frame
        public void Bytes_that_do_not_start_with_the_frame_magic_are_not_a_frame(byte[] bytes)
        {
            var info = ZstdFrame.Inspect(bytes);

            Assert.False(info.IsFrame);
            Assert.False(info.HeaderIsValid);
            Assert.False(info.DeclaresContentSize);
            Assert.Equal(0UL, info.ContentSize);
            Assert.False(info.IsExactlyOneFrame);
        }

        [Fact]
        public void A_skippable_frame_followed_by_a_frame_is_not_a_frame()
        {
            byte[] skippable = [0x50, 0x2A, 0x4D, 0x18, 0x00, 0x00, 0x00, 0x00];

            Assert.False(ZstdFrame.Inspect([.. skippable, .. Compress(Content, contentSize: true)]).IsFrame);
        }

        [Theory]
        [InlineData(new byte[] { 0x28, 0xB5, 0x2F, 0xFD })]              // the magic alone: the header is missing
        [InlineData(new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 0x28, 0x05 })]  // the reserved bit of the frame header descriptor is set
        public void A_frame_whose_header_does_not_parse_is_refused(byte[] bytes)
        {
            var info = ZstdFrame.Inspect(bytes);

            Assert.True(info.IsFrame);
            Assert.False(info.HeaderIsValid);
            Assert.False(info.DeclaresContentSize);
            Assert.Equal(0UL, info.ContentSize);
            Assert.False(info.IsExactlyOneFrame);
        }

        [Fact]
        public void A_frame_without_a_content_size_is_one_frame_that_declares_none()
        {
            var info = ZstdFrame.Inspect(Compress(Content, contentSize: false));

            Assert.True(info.IsFrame);
            Assert.True(info.HeaderIsValid);
            Assert.False(info.DeclaresContentSize);
            Assert.Equal(0UL, info.ContentSize);
            Assert.True(info.IsExactlyOneFrame);
        }

        [Fact]
        public void A_frame_may_declare_a_content_size_of_zero()
        {
            var info = ZstdFrame.Inspect(RawFrame(declaredSize: 0, payload: []));

            Assert.True(info.DeclaresContentSize);
            Assert.Equal(0UL, info.ContentSize);
            Assert.True(info.IsExactlyOneFrame);
        }

        [Fact]
        public void A_frame_followed_by_more_bytes_is_not_exactly_one_frame()
        {
            var frame = Compress(Content, contentSize: true);

            AssertNotExactlyOne([.. frame, 0]);
            AssertNotExactlyOne([.. frame, .. frame]);
        }

        [Fact]
        public void A_frame_cut_short_is_not_exactly_one_frame()
        {
            var frame = Compress(Content, contentSize: true);

            AssertNotExactlyOne(frame.AsSpan(0, frame.Length - 1).ToArray());
            AssertNotExactlyOne(RawFrame(declaredSize: 5, payload: [1, 2, 3, 4, 5]).AsSpan(0, 13).ToArray());
        }

        [Fact]
        public void A_frame_with_a_reserved_block_type_is_not_exactly_one_frame_and_does_not_decompress()
        {
            // frame header: single segment, a one-byte content size of 5; then the last block, of the reserved type 3
            byte[] frame = [0x28, 0xB5, 0x2F, 0xFD, 0x20, 0x05, 0x07, 0x00, 0x00];

            AssertNotExactlyOne(frame);

            var result = ZstdFrame.Decompress(frame, new byte[5]);
            Assert.Equal(ZstdDecompressStatus.Corrupt, result.Status);
            Assert.Equal(0, result.Written);
            Assert.IsType<ZstdException>(result.Error);
        }

        [Fact]
        public void A_frame_that_decompresses_to_another_length_than_it_declares_is_corrupt()
        {
            var result = ZstdFrame.Decompress(RawFrame(declaredSize: 6, payload: [1, 2, 3, 4, 5]), new byte[6]);

            Assert.Equal(ZstdDecompressStatus.Corrupt, result.Status);
            Assert.IsType<ZstdException>(result.Error);
        }

        [Fact]
        public void A_frame_without_a_content_size_may_not_fill_the_destination()
        {
            var destination = new byte[Content.Length + 7];
            var result = ZstdFrame.Decompress(Compress(Content, contentSize: false), destination);

            Assert.Equal(ZstdDecompressStatus.DestinationNotFilled, result.Status);
            Assert.Equal(Content.Length, result.Written);
            Assert.Null(result.Error);
            Assert.Equal(Content, destination.AsSpan(0, Content.Length).ToArray());
        }

        [Fact]
        public void A_frame_that_holds_more_than_the_destination_stops_at_its_end()
        {
            var destination = new byte[Content.Length + 2];
            var result = ZstdFrame.Decompress(Compress(Content, contentSize: false), destination.AsSpan(0, Content.Length - 1));

            Assert.Equal(ZstdDecompressStatus.DestinationTooSmall, result.Status);
            Assert.Equal(0, result.Written);
            Assert.IsType<ZstdException>(result.Error);
            Assert.Equal(0, destination[Content.Length - 1]);
            Assert.Equal(0, destination[Content.Length]);
        }


        [Theory]
        [InlineData(new byte[0], ZstdFrameHeaderStatus.Incomplete)]
        [InlineData(new byte[] { 0x28, 0xB5, 0x2F }, ZstdFrameHeaderStatus.Incomplete)]                         // the first bytes of the magic
        [InlineData(new byte[] { 0x28, 0xB5, 0x2F, 0xFD }, ZstdFrameHeaderStatus.Incomplete)]                   // the magic alone
        [InlineData(new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 0x80, 0x50, 0x00 }, ZstdFrameHeaderStatus.Incomplete)] // a 4-byte content size cut short
        [InlineData(new byte[] { 0x50, 0x2A, 0x4D, 0x18, 0x00 }, ZstdFrameHeaderStatus.Incomplete)]             // a skippable frame header cut short
        [InlineData(new byte[] { 0x01 }, ZstdFrameHeaderStatus.Invalid)]                                       // no magic begins so
        [InlineData(new byte[] { 0x29, 0xB5, 0x2F, 0xFD, 0x20, 0x00 }, ZstdFrameHeaderStatus.Invalid)]           // one bit off the magic
        [InlineData(new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 0x28, 0x05 }, ZstdFrameHeaderStatus.Invalid)]           // the reserved bit set
        [InlineData(new byte[] { 0x50, 0x2A, 0x4D, 0x18, 0x00, 0x00, 0x00, 0x00 }, ZstdFrameHeaderStatus.Skippable)]
        [InlineData(new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 0x20, 0x00, 0x01, 0x00, 0x00 }, ZstdFrameHeaderStatus.Complete)]
        public void The_header_status_is_how_zstd_reads_the_frame_header(byte[] bytes, ZstdFrameHeaderStatus expected)
        {
            var info = ZstdFrame.Inspect(bytes);

            Assert.Equal(expected, info.HeaderStatus);
            if (expected != ZstdFrameHeaderStatus.Complete)
            {
                Assert.False(info.HeaderIsValid);
                Assert.False(info.DeclaresContentSize);
                Assert.Equal(0UL, info.WindowSize);
                Assert.False(info.IsExactlyOneFrame);
            }
        }

        [Fact]
        public void The_default_info_is_an_invalid_header()
        {
            Assert.Equal(ZstdFrameHeaderStatus.Invalid, default(ZstdFrameInfo).HeaderStatus);
        }

        [Fact]
        public void A_frame_reports_the_window_it_asks_for()
        {
            var info = ZstdFrame.Inspect(FrameWithWindow(windowLog: 20, Content));

            Assert.Equal(ZstdFrameHeaderStatus.Complete, info.HeaderStatus);
            Assert.True(info.IsFrame && info.HeaderIsValid && info.DeclaresContentSize && info.IsExactlyOneFrame);
            Assert.Equal((ulong)Content.Length, info.ContentSize);
            Assert.Equal(1UL << 20, info.WindowSize);

            // a single-segment frame's window is its content size
            Assert.Equal(5UL, ZstdFrame.Inspect(RawFrame(declaredSize: 5, payload: [1, 2, 3, 4, 5])).WindowSize);
        }

        [Fact]
        public void A_declared_content_size_of_zstds_error_value_is_reported_but_the_header_is_not_valid()
        {
            // a frame header with an 8-byte content size of 2^64-2, the value ZSTD_getFrameContentSize reserves for an error
            byte[] frame = [0x28, 0xB5, 0x2F, 0xFD, 0xC0, 0x50, 0xFE, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01, 0x00, 0x00];

            var info = ZstdFrame.Inspect(frame);

            Assert.Equal(ZstdFrameHeaderStatus.Complete, info.HeaderStatus);
            Assert.True(info.IsFrame);
            Assert.False(info.HeaderIsValid);
            Assert.True(info.DeclaresContentSize);
            Assert.Equal(ulong.MaxValue - 1, info.ContentSize);
            Assert.Equal(1UL << 20, info.WindowSize);
        }

        [Fact]
        public void A_frame_within_the_window_limit_decompresses()
        {
            var destination = new byte[Content.Length];
            var result = ZstdFrame.Decompress(FrameWithWindow(windowLog: 14, Content), destination, maxWindowLog: 14);

            Assert.Equal(ZstdDecompressStatus.DestinationFilled, result.Status);
            Assert.Equal(Content, destination);

            var compressed = ZstdFrame.Decompress(Compress(Content, contentSize: true), new byte[Content.Length], maxWindowLog: 14);
            Assert.Equal(ZstdDecompressStatus.DestinationFilled, compressed.Status);
        }

        [Fact]
        public void A_window_log_outside_zstds_bounds_is_corrupt()
        {
            var result = ZstdFrame.Decompress(Compress(Content, contentSize: true), new byte[Content.Length], maxWindowLog: 5);

            Assert.Equal(ZstdDecompressStatus.Corrupt, result.Status);
            Assert.Equal(0, result.Written);
            Assert.Equal(ZstdSharp.Unsafe.ZSTD_ErrorCode.ZSTD_error_parameter_outOfBound, Assert.IsType<ZstdException>(result.Error).Code);
        }

        // The one-pass decoder writes into the destination and holds no window, so the limit refuses nothing:
        // a format that bounds the window refuses it by ZstdFrameInfo.WindowSize before it decompresses.
        [Fact]
        public void A_window_limit_does_not_refuse_a_frame_that_asks_for_more_in_one_pass()
        {
            var result = ZstdFrame.Decompress(FrameWithWindow(windowLog: 20, Content), new byte[Content.Length], maxWindowLog: 14);

            Assert.Equal(ZstdDecompressStatus.DestinationFilled, result.Status);
        }


        private static void AssertNotExactlyOne(byte[] bytes)
        {
            var info = ZstdFrame.Inspect(bytes);

            Assert.True(info.IsFrame);
            Assert.True(info.HeaderIsValid);
            Assert.False(info.IsExactlyOneFrame);
        }

        private static byte[] Compress(byte[] content, bool contentSize)
        {
            using var compressor = new Compressor(3);
            compressor.SetParameter(ZstdSharp.Unsafe.ZSTD_cParameter.ZSTD_c_contentSizeFlag, contentSize ? 1 : 0);
            return compressor.Wrap(content).ToArray();
        }

        // A single-segment frame with a one-byte content size and one raw block, written by hand.
        private static byte[] RawFrame(byte declaredSize, byte[] payload)
        {
            int blockHeader = 1 | (payload.Length << 3); // last block, type raw (0), its size
            return [0x28, 0xB5, 0x2F, 0xFD, 0x20, declaredSize, (byte)blockHeader, (byte)(blockHeader >> 8), (byte)(blockHeader >> 16), .. payload];
        }

        // A frame with a window descriptor (no single segment), a 4-byte content size and one raw block of the content.
        private static byte[] FrameWithWindow(int windowLog, byte[] content)
        {
            int blockHeader = 1 | (content.Length << 3); // last block, type raw (0), its size
            return [0x28, 0xB5, 0x2F, 0xFD, 0x80, (byte)((windowLog - 10) << 3),
                (byte)content.Length, (byte)(content.Length >> 8), (byte)(content.Length >> 16), (byte)(content.Length >> 24),
                (byte)blockHeader, (byte)(blockHeader >> 8), (byte)(blockHeader >> 16), .. content];
        }

        private static byte[] MakeContent(int length)
        {
            var random = new Random(7);
            var bytes = new byte[length];
            for (int i = 0; i < length; i++)
                bytes[i] = (byte)(i % 97 < 60 ? i % 13 : random.Next(256));
            return bytes;
        }
    }
}
