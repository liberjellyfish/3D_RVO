using System;
using System.Buffers;
using Unity.Mathematics;

namespace Rvo
{
    [Serializable]
    public struct VolumeOrbitSettings
    {
        public bool Enabled;
        public float2 CenterXZ;
        public float Radius, RadialHalfWidth, CenterHeight, VerticalHalfWidth, AngularSpeed;

        public static VolumeOrbitSettings Reef => new VolumeOrbitSettings
        {
            Enabled = true, Radius = 28, RadialHalfWidth = 7,
            CenterHeight = 42, VerticalHalfWidth = 4, AngularSpeed = 0.09f
        };
        internal float DistanceToBand(float3 position)
        {
            float radial = math.abs(math.distance(position.xz, CenterXZ) - Radius) - RadialHalfWidth;
            float vertical = math.abs(position.y - CenterHeight) - VerticalHalfWidth;
            return math.length(math.max(new float2(radial, vertical), 0));
        }

        internal void Validate(NavigationVolume map)
        {
            float inner = Radius - RadialHalfWidth, outer = Radius + RadialHalfWidth;
            float bottom = CenterHeight - VerticalHalfWidth, top = CenterHeight + VerticalHalfWidth;
            float clearance = map.ClearanceRadius;
            if (!math.all(math.isfinite(CenterXZ)) || !math.all(math.isfinite(new float4(inner, outer, bottom, top))) ||
                inner <= 0 || RadialHalfWidth <= 0 || VerticalHalfWidth <= 0 ||
                !math.isfinite(AngularSpeed) || AngularSpeed <= 0 ||
                math.any(CenterXZ - outer <= map.Min.xz + clearance) || math.any(CenterXZ + outer >= map.Max.xz - clearance) ||
                bottom <= map.Min.y + clearance || top >= map.Max.y - clearance)
                throw new ArgumentException("The orbital band must fit inside the navigation volume with clearance.");

            for (int i = 0; i < map.ObstacleCount; i++)
            {
                var box = map.Obstacle(i);
                if (box.Max.y + clearance < bottom || box.Min.y - clearance > top) continue;
                float2 low = box.Min.xz - clearance, high = box.Max.xz + clearance;
                float2 far = math.max(math.abs(low - CenterXZ), math.abs(high - CenterXZ));
                if (math.distancesq(CenterXZ, math.clamp(CenterXZ, low, high)) <= outer * outer &&
                    math.lengthsq(far) >= inner * inner)
                    throw new ArgumentException($"Obstacle {i} intersects the orbital band.");
            }
        }
    }

    public enum VolumeOrbitPhase : byte { OriginalGoal, Joining, Orbiting }

    internal sealed class VolumeOrbit : IDisposable
    {
        public VolumeOrbitSettings Settings { get; }
        public int JoiningCount { get; private set; }
        public int OrbitingCount { get; private set; }
        private readonly float3[] entries;
        private readonly float3[][] routes;
        private readonly int[] routeCounts;
        private readonly long[] originalArrivalTicks;

        public VolumeOrbit(in VolumeOrbitSettings settings, NavigationVolume map, int count)
        {
            settings.Validate(map);
            Settings = settings;
            routes = new float3[count][];
            routeCounts = new int[count];
            originalArrivalTicks = new long[count];
            Array.Fill(originalArrivalTicks, -1);
            entries = new float3[count];
        }

        public long OriginalArrivalTick(int index) => originalArrivalTicks[index];
        public float3 Entry(int index) => entries[index];

        public void Prepare(in AgentInitializationView agents, NavigationVolume map,
            IVolumePathfinder search, in VolumeSettings volume, float3[] scratch)
        {
            int count = entries.Length;
            var angles = new float[count];
            var order = new int[count];
            for (int i = 0; i < count; i++)
            {
                float2 offset = agents.Goals[i].xz - Settings.CenterXZ;
                float angle = math.atan2(offset.y, offset.x);
                angles[i] = angle < 0 ? angle + 2 * math.PI : angle;
                order[i] = i;
            }
            Array.Sort(order, (a, b) =>
            {
                int compare = angles[a].CompareTo(angles[b]);
                return compare != 0 ? compare : a.CompareTo(b);
            });

            int sections = math.clamp((count + 63) / 64, 4, 32);
            int radial = (int)math.ceil(math.sqrt(sections * 2));
            int vertical = (sections + radial - 1) / radial;
            int bands = radial * vertical;
            for (int rank = 0; rank < count; rank++)
            {
                int i = order[rank], band = rank % bands;
                int bandCount = (count - 1 - band) / bands + 1;
                float radius = Settings.Radius + ((band % radial + 0.5f) - radial * 0.5f) * (Settings.RadialHalfWidth / 4);
                float height = Settings.CenterHeight + ((band / radial + 0.5f) - vertical * 0.5f) * (Settings.VerticalHalfWidth / 2);
                float angle = 2 * math.PI * (rank / bands + (band + 0.5f) / bands) / bandCount;
                math.sincos(angle, out float sine, out float cosine);
                var entry = new float3(Settings.CenterXZ.x + radius * cosine, height, Settings.CenterXZ.y + radius * sine);
                entries[i] = entry;
                int length = PrepareRoute(map, search, volume, agents.Goals[i], entry,
                    agents.Parameters[i].ArrivalDistance, Settings.CenterHeight - Settings.VerticalHalfWidth, scratch);
                if (length < 2)
                    throw new InvalidOperationException($"Cannot prepare a clear departure from original goal {i}.");
                var route = ArrayPool<float3>.Shared.Rent(length);
                Array.Copy(scratch, route, length);
                routes[i] = route;
                routeCounts[i] = length;
            }
        }

        private static int PrepareRoute(NavigationVolume map, IVolumePathfinder search,
            in VolumeSettings volume, float3 start, float3 end, float tolerance, float exitHeight, float3[] scratch)
        {
            scratch[0] = start; scratch[1] = end;
            if (map.SegmentClear(start, end, tolerance)) return 2;

            var exit = new float3(start.x, exitHeight, start.z);
            if (TryConnector(map, start, exit, end, tolerance, scratch)) return 3;
            for (float offset = 2; offset <= 16; offset *= 2)
                for (int direction = 0; direction < 16; direction++)
                {
                    math.sincos(direction * (math.PI / 8), out float sine, out float cosine);
                    var candidate = exit + new float3(cosine * offset, 0, sine * offset);
                    if (TryConnector(map, start, candidate, end, tolerance, scratch)) return 3;
                }

            // Search to the local exit when possible to keep the reef search short.
            var target = map.SegmentClear(exit, end) ? exit : end;
            int count = SearchRoute(map, search, volume, start, target, tolerance, scratch);
            if (count == 0 && math.any(target != end))
                return SearchRoute(map, search, volume, start, end, tolerance, scratch);
            if (count > 0 && math.any(target != end)) scratch[count++] = end;
            return count;
        }

        private static bool TryConnector(NavigationVolume map, float3 start, float3 exit, float3 end,
            float tolerance, float3[] scratch)
        {
            if (!map.SegmentClear(start, exit, tolerance) || !map.SegmentClear(exit, end)) return false;
            scratch[1] = exit; scratch[2] = end;
            return true;
        }

        private static int SearchRoute(NavigationVolume map, IVolumePathfinder search,
            in VolumeSettings volume, float3 start, float3 target, float tolerance, float3[] scratch)
        {
            var graph = volume.UseCoarseRoutes && volume.HeuristicWeight > 1 && map.Coarse != null ? map.Coarse : map;
            while (true)
            {
                search.Begin(graph, start, target, volume.HeuristicWeight, false, endpointMap: map);
                while (search.Status == VolumePathStatus.Pending) search.Advance(volume.ExpansionsPerTick);
                if (search.Status == VolumePathStatus.Ready)
                {
                    int count = search.CopyPath(scratch);
                    if (count >= 2 && map.SegmentClear(start, scratch[1], tolerance)) return count;
                    count = search.CopyPath(scratch, false);
                    // Choose a safe departure at useful steering distance, then keep the original path suffix.
                    for (int first = count - 1; first > 0; first--)
                    {
                        if (math.distancesq(start, scratch[first]) <= tolerance * tolerance ||
                            !map.SegmentClear(start, scratch[first], tolerance)) continue;
                        Array.Copy(scratch, first, scratch, 1, count - first);
                        return count - first + 1;
                    }
                }
                if (graph == map) return 0;
                graph = map;
            }
        }

        public float3[] BeginJoining(int i, long tick, out int count)
        {
            originalArrivalTicks[i] = tick;
            JoiningCount++;
            var route = routes[i]; routes[i] = null;
            count = routeCounts[i];
            return route;
        }

        public void BeginOrbiting()
        {
            JoiningCount--;
            OrbitingCount++;
        }

        internal static float3 Preferred(in VolumeOrbitSettings settings, float3 position, float3 entry, float maxSpeed)
        {
            float2 offset = position.xz - settings.CenterXZ;
            float radius = math.length(offset), reference = math.distance(entry.xz, settings.CenterXZ);
            float2 radial = math.normalizesafe(offset, math.normalizesafe(entry.xz - settings.CenterXZ));
            float2 tangent = new float2(-radial.y, radial.x);
            float2 horizontal = tangent * math.min(reference * settings.AngularSpeed, maxSpeed * 0.85f) +
                radial * math.clamp((reference - radius) * 0.8f, -maxSpeed * 0.35f, maxSpeed * 0.35f);
            return new float3(horizontal.x, math.clamp((entry.y - position.y) * 0.8f,
                -maxSpeed * 0.35f, maxSpeed * 0.35f), horizontal.y);
        }

        public void Dispose()
        {
            foreach (var route in routes) if (route != null) ArrayPool<float3>.Shared.Return(route);
        }
    }
}
