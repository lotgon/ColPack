#if !NET
namespace ColPack.Tests
{
    /// <summary>The few .NET 7+ helpers the tests use, for the net472 run.</summary>
    internal static class TestCompat
    {
        public static IOrderedEnumerable<T> Order<T>(this IEnumerable<T> source) => source.OrderBy(x => x);

        public static long NextInt64(this Random random) => random.NextInt64(0, long.MaxValue);

        public static long NextInt64(this Random random, long minValue, long maxValue)
        {
            var bytes = new byte[8];
            random.NextBytes(bytes);
            ulong range = (ulong)(maxValue - minValue);
            return range == 0 ? minValue : minValue + (long)(BitConverter.ToUInt64(bytes, 0) % range);
        }
    }
}
#endif
