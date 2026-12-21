namespace FrameTwins
{
    internal static class PixelMath
    {
        // Pixel and channel-sum differences are bounded and cannot be Int32.MinValue.
        internal static int AbsDifference(int value)
        {
            int sign = value >> 31;
            return (value ^ sign) - sign;
        }
    }
}
