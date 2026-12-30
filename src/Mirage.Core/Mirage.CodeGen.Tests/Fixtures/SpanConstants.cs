// Spans of constant numbers: the compiler keeps the numbers as data in the assembly, and the span points at them there.
// .NET throws for data that isn't aligned to the size of a number.
using System;
using Mirage;

namespace WeaverFixtures
{
    public partial class SpanConstantsBehaviour : NetworkBehaviour
    {
        [SyncVar] public int value;

        // odd numbers of bytes, so that what comes after them is only aligned if whoever writes the assembly sees to it
        public int Bytes()
        {
            ReadOnlySpan<byte> five = [1, 2, 3, 4, 5], three = [6, 7, 8], seven = [1, 1, 1, 1, 1, 1, 9];
            return five[4] + three[2] + seven[6];
        }

        public short Shorts() { ReadOnlySpan<short> s = [10, 20, 30]; return s[2]; }
        public int Ints() { ReadOnlySpan<int> s = [100, 200, 300, 400, 500]; return s[4]; }
        public float Floats() { ReadOnlySpan<float> s = [1.5f, 2.5f, 3.5f]; return s[2]; }
        public long Longs() { ReadOnlySpan<long> s = [1L << 40, 1L << 41, 1L << 42]; return s[2]; }
        public double Doubles() { ReadOnlySpan<double> s = [0.25, 0.5, 0.75]; return s[2]; }
    }
}
