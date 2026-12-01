using System;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>
    /// Which side of a road a building stands on. The one rule, shared by the mod's export job (Burst, with the
    /// exact curve tangent) and the builder's fallback (with the polyline): the sign of the cross product of the
    /// tangent with the vector from the curve point to the building, in the ground plane (x east, z north).
    /// </summary>
    public static class StreetSide
    {
        public const int Left = 0;
        public const int Right = 1;

        public static int Of(float tangentX, float tangentZ, float toBuildingX, float toBuildingZ) =>
            tangentX * toBuildingZ - tangentZ * toBuildingX >= 0f ? Left : Right;

        public static int Of(long tangentX, long tangentZ, long toBuildingX, long toBuildingZ) =>
            tangentX * toBuildingZ - tangentZ * toBuildingX >= 0 ? Left : Right;
    }

    /// <summary>Integer geometry on centimetre coordinates: everything that decides a plan is exact.</summary>
    internal static class FixedGeometry
    {
        public static long Cross(long ax, long az, long bx, long bz) => ax * bz - az * bx;

        /// <summary>Orientation of c relative to the line a->b: positive left (counter-clockwise), negative right.</summary>
        public static int Orient(long ax, long az, long bx, long bz, long cx, long cz) =>
            Math.Sign(Cross(bx - ax, bz - az, cx - ax, cz - az));

        /// <summary>Exact integer square root (floor), deterministic on every machine.</summary>
        public static long ISqrt(long v)
        {
            if (v <= 0) return 0;
            long r = (long)Math.Sqrt(v);
            while (r * r > v) r--;
            while ((r + 1) * (r + 1) <= v) r++;
            return r;
        }

        public static long Distance(long ax, long az, long bx, long bz)
        {
            long dx = bx - ax, dz = bz - az;
            return ISqrt(dx * dx + dz * dz);
        }

        /// <summary>
        /// Whether segments p0-p1 and q0-q1 cross at a single interior point of both. Touching at an end, or running
        /// along each other, doesn't count.
        /// </summary>
        public static bool ProperCross(long p0x, long p0z, long p1x, long p1z, long q0x, long q0z, long q1x, long q1z)
        {
            int o1 = Orient(p0x, p0z, p1x, p1z, q0x, q0z);
            int o2 = Orient(p0x, p0z, p1x, p1z, q1x, q1z);
            int o3 = Orient(q0x, q0z, q1x, q1z, p0x, p0z);
            int o4 = Orient(q0x, q0z, q1x, q1z, p1x, p1z);
            return o1 != 0 && o2 != 0 && o3 != 0 && o4 != 0 && o1 != o2 && o3 != o4;
        }

        /// <summary>
        /// Where p0-p1 crosses q0-q1 (they must cross properly), as the fraction along p in 1/65536ths and the
        /// rounded point. Integer only.
        /// </summary>
        public static void Intersect(long p0x, long p0z, long p1x, long p1z, long q0x, long q0z, long q1x, long q1z,
            out long fracP, out long fracQ, out int x, out int z)
        {
            long rx = p1x - p0x, rz = p1z - p0z, sx = q1x - q0x, sz = q1z - q0z;
            long denom = Cross(rx, rz, sx, sz);
            long tNum = Cross(q0x - p0x, q0z - p0z, sx, sz);
            long uNum = Cross(q0x - p0x, q0z - p0z, rx, rz);
            if (denom < 0) { denom = -denom; tNum = -tNum; uNum = -uNum; }
            // Products stay well inside a long: coordinates are under 2^22 cm, differences under 2^23, crosses under 2^47.
            fracP = MulDiv(tNum, 65536, denom);
            fracQ = MulDiv(uNum, 65536, denom);
            x = (int)(p0x + MulDivRound(rx, tNum, denom));
            z = (int)(p0z + MulDivRound(rz, tNum, denom));
        }

        /// <summary>a * b / c, floored, without overflow for |a|, |c| under 2^47 and |b| under 2^24.</summary>
        private static long MulDiv(long a, long b, long c)
        {
            decimal v = (decimal)a * b / c;
            return (long)Math.Floor(v);
        }

        private static long MulDivRound(long a, long b, long c)
        {
            decimal v = (decimal)a * b / c;
            return (long)Math.Round(v, MidpointRounding.AwayFromZero);
        }

        /// <summary>Winding-number point-in-polygon on integer coordinates; points on the boundary count as inside.</summary>
        public static bool InPolygon(long px, long pz, int[] xs, int[] zs, int first, int count)
        {
            if (count < 3) return false;
            int winding = 0;
            for (int i = 0; i < count; i++)
            {
                int j = i + 1 == count ? 0 : i + 1;
                long ax = xs[first + i], az = zs[first + i], bx = xs[first + j], bz = zs[first + j];
                long o = Cross(bx - ax, bz - az, px - ax, pz - az);
                if (o == 0 && Math.Min(ax, bx) <= px && px <= Math.Max(ax, bx) && Math.Min(az, bz) <= pz && pz <= Math.Max(az, bz))
                    return true;
                if (az <= pz)
                {
                    if (bz > pz && o > 0) winding++;
                }
                else if (bz <= pz && o < 0)
                {
                    winding--;
                }
            }
            return winding != 0;
        }

        /// <summary>Squared distance from p to segment a-b (in cm², as a double: for nearest-segment lookups only).</summary>
        public static double SegmentDistanceSquared(long px, long pz, long ax, long az, long bx, long bz, out double along)
        {
            double dx = bx - ax, dz = bz - az;
            double len2 = dx * dx + dz * dz;
            along = len2 > 0 ? ((px - ax) * dx + (pz - az) * dz) / len2 : 0;
            if (along < 0) along = 0; else if (along > 1) along = 1;
            double cx = ax + along * dx - px, cz = az + along * dz - pz;
            return cx * cx + cz * cz;
        }

        /// <summary>Compares two nonzero direction vectors by angle, counter-clockwise from east: negative when a comes first.</summary>
        public static int CompareAngle(long ax, long az, long bx, long bz)
        {
            int ha = az > 0 || (az == 0 && ax > 0) ? 0 : 1;
            int hb = bz > 0 || (bz == 0 && bx > 0) ? 0 : 1;
            if (ha != hb) return ha - hb;
            long c = Cross(ax, az, bx, bz);
            return c > 0 ? -1 : c < 0 ? 1 : 0;
        }
    }
}
