using System;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;

namespace ElectionAtlas.Lab
{
    /// <summary>
    /// A made-up city for trying the precinct pipeline without the game: a gridded old town with arterials and a railway,
    /// a river crossed by one bridge, a suburb with cul-de-sacs, a highway, a loop-free rural road, four districts, towers
    /// downtown and houses outside it, and polling place candidates. Not a calibration input.
    /// </summary>
    internal static class PrecinctSampleCity
    {
        public static PrecinctInput Build()
        {
            var rng = new Random(7);
            var b = new PrecinctInputBuilder { Source = "synthetic sample city (Lab)" };
            int oldTown = b.District("Old Town", -60, -60, 750, 600);
            int riverside = b.District("Riverside", 750, -60, 1560, 600);
            int northEnd = b.District("North End", -60, 600, 1560, 1180);
            int eastBank = b.District("East Bank", 1560, -60, 4800, 1000);
            int DistrictAt(double x, double z) =>
                x >= 1560 ? (z < 1000 ? eastBank : -1) : z >= 600 ? (z < 1180 ? northEnd : -1) : x < 750 ? oldTown : riverside;

            // Old town: 16 x 12 nodes, 100 m apart, arterials every fourth street, a railway along z = 600.
            var grid = new int[16, 12];
            for (int i = 0; i < 16; i++)
                for (int j = 0; j < 12; j++)
                    grid[i, j] = b.Node(i * 100, j * 100);
            for (int i = 0; i < 16; i++)
                for (int j = 0; j < 12; j++)
                {
                    if (i + 1 < 16) b.Edge(grid[i, j], grid[i + 1, j], j == 6 ? RoadClass.Rail : j % 4 == 0 ? RoadClass.Arterial : RoadClass.Local);
                    if (j + 1 < 12) b.Edge(grid[i, j], grid[i, j + 1], i % 4 == 0 ? RoadClass.Arterial : RoadClass.Local);
                }

            // A highway along the west edge, joined to the old town at one junction.
            int h0 = b.Node(-150, -250), h1 = b.Node(-150, 400), h2 = b.Node(-150, 1400);
            b.Edge(h0, h1, RoadClass.Highway);
            b.Edge(h1, h2, RoadClass.Highway);
            b.Edge(h1, grid[0, 4], RoadClass.Arterial);

            // East bank: a curving suburb, 8 x 8 nodes 120 m apart, across a river crossed by one bridge.
            var sub = new int[8, 8];
            for (int i = 0; i < 8; i++)
                for (int j = 0; j < 8; j++)
                    sub[i, j] = b.Node(1800 + i * 120 + 15 * Math.Sin(j * 0.9), j * 120 + 10 * Math.Cos(i * 0.7));
            for (int i = 0; i < 8; i++)
                for (int j = 0; j < 8; j++)
                {
                    if (i + 1 < 8) b.Edge(sub[i, j], sub[i + 1, j], j == 4 ? RoadClass.Arterial : RoadClass.Local);
                    if (j + 1 < 8) b.Edge(sub[i, j], sub[i, j + 1]);
                }
            b.Edge(grid[15, 5], sub[0, 4], RoadClass.Arterial, RoadEdgeFlags.Elevated); // the bridge
            // Cul-de-sacs into some suburban blocks.
            for (int i = 0; i < 7; i += 2)
                for (int j = 0; j < 7; j += 3)
                {
                    var a = sub[i, j];
                    int tip = b.Node(1800 + i * 120 + 60, j * 120 + 55);
                    b.Edge(a, tip);
                }

            // A loop-free rural road east of the suburb, with farm branches.
            int prev = sub[7, 3];
            for (int k = 1; k <= 14; k++)
            {
                int next = b.Node(2640 + k * 150, 360 + 60 * Math.Sin(k * 0.6));
                b.Curve(prev, next, new[] { (2640 + k * 150 - 75.0, 360 + 60 * Math.Sin(k * 0.6) + 20) });
                if (k % 3 == 0) b.Edge(next, b.Node(2640 + k * 150 + 20, 600 + 40 * (k % 2)));
                prev = next;
            }

            // Homes: towers downtown (near (450, 300)), houses elsewhere, a few farms. Slots vary with the place.
            var sofar = b.Build();
            for (int e = 0; e < sofar.Edges.Length; e++)
            {
                var edge = sofar.Edges[e];
                if (edge.Class == RoadClass.Rail || edge.Class == RoadClass.Highway || !edge.IsSurface) continue;
                var a = sofar.Nodes[edge.Start];
                var c = sofar.Nodes[edge.End];
                double ax = a.X / 100.0, az = a.Z / 100.0, dx = c.X / 100.0 - ax, dz = c.Z / 100.0 - az;
                double len = Math.Sqrt(dx * dx + dz * dz);
                if (len < 5) continue;
                double nx = -dz / len, nz = dx / len;
                double mx = ax + dx / 2, mz = az + dz / 2;
                double downtown = Math.Max(0, 1 - Math.Sqrt((mx - 450) * (mx - 450) + (mz - 300) * (mz - 300)) / 700);
                bool rural = mx > 2700;
                int perSide = rural ? (rng.Next(3) == 0 ? 1 : 0) : downtown > 0.5 ? 2 : 4;
                for (int k = 0; k < perSide; k++)
                    for (int side = 0; side < 2; side++)
                    {
                        double t = (k + 0.5) / perSide;
                        double sgn = side == 0 ? 1 : -1;
                        double hx = ax + dx * t + sgn * 10 * nx, hz = az + dz * t + sgn * 10 * nz;
                        int voters = rural ? rng.Next(2, 6) : downtown > 0.5 ? rng.Next(60, 180) : rng.Next(4, 14);
                        b.Home(e, t, hx, hz, DistrictAt(hx, hz), Slots(rng, voters, downtown, rural, hx), side == 0 ? StreetSide.Left : StreetSide.Right);
                    }
            }

            // Polling place candidates.
            int n = 0;
            for (int e = 0; e < sofar.Edges.Length; e += 23)
            {
                var edge = sofar.Edges[e];
                if (edge.Class == RoadClass.Rail || edge.Class == RoadClass.Highway || !edge.IsSurface) continue;
                var a = sofar.Nodes[edge.Start];
                var c = sofar.Nodes[edge.End];
                double x = (a.X + c.X) / 200.0 + 12, z = (a.Z + c.Z) / 200.0 + 12;
                var kind = (n++ % 4) switch { 0 => PollingKind.School, 1 => PollingKind.Park, 2 => PollingKind.FireStation, _ => PollingKind.PostFacility };
                b.Candidate(kind, e, 0.5, x, z, DistrictAt(x, z), $"{kind} {n}");
            }

            var input = b.Build();
            input.City = "Sample City";
            return input;
        }

        /// <summary>A home's voters spread over a few slots: towers younger and more educated, rural homes older and poorer.</summary>
        private static SlotCount[] Slots(Random rng, int voters, double downtown, bool rural, double x)
        {
            int groups = Math.Min(voters, 1 + rng.Next(3));
            var slots = new SlotCount[groups];
            int left = voters;
            for (int i = 0; i < groups; i++)
            {
                int count = i == groups - 1 ? left : Math.Max(1, left / (groups - i) + rng.Next(-1, 2));
                count = Math.Min(count, left - (groups - 1 - i));
                left -= count;
                var age = rural && rng.Next(2) == 0 ? AgeBand.Elderly : AgeBand.Adult;
                int education = Math.Max(0, Math.Min(4, (int)Math.Round(1 + 3 * downtown + rng.Next(-1, 2) - (rural ? 1 : 0))));
                int wealth = Math.Max(0, Math.Min(3, (int)Math.Round(1.5 + (x > 1800 ? 1 : 0) - 1.5 * downtown + rng.Next(-1, 2))));
                var job = age == AgeBand.Elderly ? JobSector.Retired : (JobSector)new[] { 0, 1, 2, 3 }[rng.Next(4)];
                int slot = GroupKey.Encode(0, age, education, wealth, job);
                int happiness = 35 + rng.Next(40) + (x > 1800 ? 10 : 0);
                slots[i] = new SlotCount { Slot = slot, Count = count, HappinessSum = count * happiness };
            }
            return slots;
        }
    }
}
