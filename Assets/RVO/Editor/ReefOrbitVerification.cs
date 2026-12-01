using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Unity.Mathematics;
using UnityEditor;

namespace Rvo.Editor
{
    public static class ReefOrbitVerification
    {
        public static void Run()
        {
            var profile = AssetDatabase.LoadAssetAtPath<SimulationProfile>(OceanReefBuilder.Folder + "/ReefNavigation.asset");
            if (!profile.Orbit.Enabled) throw new InvalidOperationException("Enable the reef orbit before profiling.");
            string folder = ReefPerformance.Argument("-reef-output", "Temp/ReefOrbitVerification");
            Directory.CreateDirectory(folder);
            string counts = ReefPerformance.Argument("-orbit-agents", "128,1024,2048");
            int deadline = int.Parse(ReefPerformance.Argument("-orbit-deadline-ticks", "4200"));
            bool checkPairs = ReefPerformance.Argument("-orbit-check-pairs", "1") != "0";
            var map = profile.BakedVolume.Load(profile.Volume, profile.Scenario.VolumeClearanceRadius);
            var settings = profile.Simulation;
            settings.MeasureStages = true;
            settings.AgentCount = 16;
            var warm = Phase3ModuleFactory.Create(settings, profile.Scenario, profile.Volume, map, out _, out _, profile.Orbit);
            using (var world = new SimulationWorld(settings, profile.Scenario, warm))
                for (int i = 0; i < 5; i++) world.Step();
            foreach (string count in counts.Split(','))
            {
                settings.AgentCount = int.Parse(count);
                Verify(profile, settings, map, folder, deadline, checkPairs);
            }
        }

        private static void Verify(SimulationProfile profile, in SimulationSettings settings, NavigationVolume map,
            string folder, int deadline, bool checkPairs)
        {
            var clock = Stopwatch.StartNew();
            var modules = Phase3ModuleFactory.Create(settings, profile.Scenario, profile.Volume, map, out var navigation,
                out var solver, profile.Orbit);
            using var world = new SimulationWorld(settings, profile.Scenario, modules);
            double setup = clock.Elapsed.TotalMilliseconds;
            int n = settings.AgentCount;
            int period = (int)math.ceil(2 * math.PI / (profile.Orbit.AngularSpeed * settings.FixedDeltaTime));
            int steadyDeadline = (int)math.ceil(1.25f * period);
            var times = new double[deadline + steadyDeadline];
            var bins = new int[12];
            var sweep = new SweepPoint[n];
            var curve = new StringBuilder("tick,original,joining,orbiting,ring_fraction,tangential_alignment,occupied_sectors,density_cv,poor_progress,failures\n");
            long staticViolations = 0, dynamicPairs = 0, allocations = 0, limited = 0, truncated = 0;
            int original = 0, originalComplete = 0, joined = 0, zeroHandoffs = 0;
            int steadyMinOccupied = bins.Length, last = 0;
            float steadyMinFraction = 1, steadyMinAlignment = 1, steadyMaxCv = 0, maxSlowSeconds = 0;
            var slowTicks = new int[n];
            var revolutions = new double[n];
            double minRevolutions = 0;
            double navTotal = 0, neighborTotal = 0, avoidanceTotal = 0;
            for (int t = 1; t <= times.Length; t++)
            {
                world.Step();
                var current = world.Snapshot;
                var step = world.DebugSnapshot;
                var metrics = world.LastMetrics;
                last = t;
                times[t - 1] = metrics.TotalSimulationMilliseconds;
                navTotal += metrics.PreferredMilliseconds; neighborTotal += metrics.NeighborMilliseconds;
                avoidanceTotal += metrics.AvoidanceMilliseconds; allocations += metrics.ManagedAllocatedBytes;
                limited += solver.LastLimitedAgents;
                float maxRadius = 0, maxMovement = 0;
                int slow = 0;
                for (int i = 0; i < n; i++)
                {
                    var start = step.Inputs.Positions[i];
                    var end = current.Positions[i];
                    if (!map.SegmentClear(start, end)) staticViolations++;
                    if (navigation.OriginalArrivalTick(i) == t - 1)
                    {
                        original++;
                        if (math.lengthsq(step.Preferred[i]) < 1e-8f) zeroHandoffs++;
                        if (original == n) originalComplete = t - 1;
                    }
                    if (step.Neighbors.DroppedCounts[i] > 0) truncated++;
                    bool stalled = navigation.OriginalArrivalTick(i) >= 0 && math.lengthsq(current.Velocities[i]) < 0.01f;
                    slowTicks[i] = stalled ? slowTicks[i] + 1 : 0;
                    if (stalled) slow++;
                    maxSlowSeconds = math.max(maxSlowSeconds, slowTicks[i] * settings.FixedDeltaTime);
                    if (!checkPairs) continue;
                    float radius = current.Parameters[i].Radius;
                    float3 movement = end - start;
                    sweep[i] = new SweepPoint { Start = start, Movement = movement, Radius = radius };
                    maxRadius = math.max(maxRadius, radius);
                    maxMovement = math.max(maxMovement, math.length(movement));
                }
                if (checkPairs) dynamicPairs += CountPairs(sweep, 2 * (maxRadius + maxMovement));
                if (joined > 0)
                {
                    minRevolutions = double.PositiveInfinity;
                    for (int i = 0; i < n; i++)
                    {
                        float2 before = step.Inputs.Positions[i].xz - profile.Orbit.CenterXZ;
                        float2 after = current.Positions[i].xz - profile.Orbit.CenterXZ;
                        revolutions[i] += math.atan2(before.x * after.y - before.y * after.x, math.dot(before, after)) / (2 * math.PI);
                        minRevolutions = Math.Min(minRevolutions, revolutions[i]);
                    }
                }
                if (joined == 0 && navigation.OrbitingCount == n) joined = t;
                if (t % 30 == 0 || t == joined)
                {
                    var orbit = profile.Orbit;
                    Array.Clear(bins, 0, bins.Length);
                    int contained = 0, occupied = 0;
                    float alignment = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (navigation.OrbitPhase(i) != VolumeOrbitPhase.Orbiting) continue;
                        var r = current.Positions[i].xz - orbit.CenterXZ;
                        float angle = math.atan2(r.y, r.x);
                        if (angle < 0) angle += 2 * math.PI;
                        bins[math.min(bins.Length - 1, (int)(angle * bins.Length / (2 * math.PI)))]++;
                        if (math.abs(math.length(r) - orbit.Radius) <= orbit.RadialHalfWidth &&
                            math.abs(current.Positions[i].y - orbit.CenterHeight) <= orbit.VerticalHalfWidth) contained++;
                        alignment += math.dot(math.normalizesafe(current.Velocities[i]),
                            math.normalizesafe(new float3(-r.y, 0, r.x)));
                    }
                    float mean = (float)navigation.OrbitingCount / bins.Length, variance = 0;
                    foreach (int count in bins)
                    {
                        if (count > 0) occupied++;
                        variance += math.square(count - mean);
                    }
                    float cv = mean > 0 ? math.sqrt(variance / bins.Length) / mean : 0;
                    float fraction = (float)contained / n;
                    alignment /= n;
                    if (joined > 0)
                    {
                        steadyMinFraction = math.min(steadyMinFraction, fraction);
                        steadyMinAlignment = math.min(steadyMinAlignment, alignment);
                        steadyMinOccupied = math.min(steadyMinOccupied, occupied);
                        steadyMaxCv = math.max(steadyMaxCv, cv);
                    }
                    curve.AppendLine(FormattableString.Invariant(
                        $"{t},{original},{navigation.JoiningCount},{navigation.OrbitingCount},{fraction:F4},{alignment:F4},{occupied},{cv:F4},{slow},{navigation.FailedCount}"));
                }
                if (t % 300 == 0) UnityEngine.Debug.Log($"Reef orbit {n} tick {t}: original {original}, joining {navigation.JoiningCount}, orbiting {navigation.OrbitingCount}, failed {navigation.FailedCount}");
                if ((joined == 0 && t == deadline) || (joined > 0 &&
                    (minRevolutions >= 1 || t >= joined + steadyDeadline))) break;
            }

            Array.Sort(times, 0, last);
            double p95 = times[(int)math.ceil(last * 0.95) - 1];
            string header = "agents,ticks,original,orbiting,original_complete_tick,all_joined_tick,nominal_period_ticks,setup_ms,p95_ms,nav_mean_ms,neighbor_mean_ms,avoid_mean_ms,zero_handoffs,static_violations,pair_collisions,limited_agent_ticks,truncated_agent_ticks,max_stall_s,min_ring_fraction,min_alignment,min_occupied_sectors,max_density_cv,min_revolutions,main_thread_gc_bytes";
            string result = FormattableString.Invariant(
                $"{n},{last},{original},{navigation.OrbitingCount},{originalComplete},{joined},{period},{setup:F3},{p95:F3},{navTotal / last:F3},{neighborTotal / last:F3},{avoidanceTotal / last:F3},{zeroHandoffs},{staticViolations},{(checkPairs ? dynamicPairs : -1)},{limited},{truncated},{maxSlowSeconds:F3},{(joined > 0 ? steadyMinFraction : float.NaN):F4},{(joined > 0 ? steadyMinAlignment : float.NaN):F4},{(joined > 0 ? steadyMinOccupied : 0)},{(joined > 0 ? steadyMaxCv : float.NaN):F4},{minRevolutions:F5},{allocations}");
            File.WriteAllText(Path.Combine(folder, $"orbit-{n}.csv"), header + "\n" + result + "\n");
            File.WriteAllText(Path.Combine(folder, $"orbit-{n}-curve.csv"), curve.ToString());
            UnityEngine.Debug.Log(header + "\n" + result);
        }

        private struct SweepPoint : IComparable<SweepPoint>
        {
            public float3 Start, Movement;
            public float Radius;
            public int CompareTo(SweepPoint other) => Start.x.CompareTo(other.Start.x);
        }

        private static int CountPairs(SweepPoint[] points, float bound)
        {
            // Independent sweep-and-prune conservatively covers even pairs omitted by ORCA or its sweep hash.
            Array.Sort(points);
            int count = 0;
            for (int i = 0; i < points.Length; i++)
            {
                var a = points[i];
                for (int j = i + 1; j < points.Length; j++)
                {
                    var b = points[j];
                    float3 relative = b.Start - a.Start;
                    if (relative.x > bound) break;
                    if (math.abs(relative.y) > bound || math.abs(relative.z) > bound) continue;
                    float3 delta = b.Movement - a.Movement;
                    float squared = math.lengthsq(delta);
                    float t = squared > 0 ? math.saturate(-math.dot(relative, delta) / squared) : 0;
                    if (math.lengthsq(relative + t * delta) < math.square(a.Radius + b.Radius - 0.0001f)) count++;
                }
            }
            return count;
        }
    }
}
