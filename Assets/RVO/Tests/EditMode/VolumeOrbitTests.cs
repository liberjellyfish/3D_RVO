using NUnit.Framework;
using Unity.Mathematics;

namespace Rvo.Tests
{
    public sealed class VolumeOrbitTests
    {
        [TestCase(ExecutionBackend.Reference)]
        [TestCase(ExecutionBackend.JobsBurst)]
        public void FirstArrivalChangesOnlyThatFishAndTheOrbitDoesNotRequestPaths(ExecutionBackend backend)
        {
            var settings = SimulationSettings.Default;
            settings.AgentCount = 2;
            settings.Dimension = SimulationDimension.Full3D;
            settings.Avoidance = AvoidanceAlgorithm.ORCA;
            settings.Backend = backend;
            var volume = VolumeSettings.Default;
            volume.Resolution = 32;
            volume.CellSize = 1;
            volume.SearchCapacity = 4096;
            var map = VolumeBake.Bake(volume, 0.25f, System.Array.Empty<VolumeBox>());
            var orbit = new VolumeOrbitSettings { Enabled = true, Radius = 7, RadialHalfWidth = 2,
                CenterHeight = 4, VerticalHalfWidth = 2, AngularSpeed = 0.2f };
            using var data = new AgentStorage(2);
            using var navigation = new VolumeNavigation(volume, map, 2, backend, orbit);
            var initial = data.Initialization;
            var original = new float3(3, -3, 0);
            for (int i = 0; i < 2; i++)
            {
                initial.Ids[i] = i;
                initial.Parameters[i] = new AgentParameters { Radius = 0.25f, MaxSpeed = 3, ArrivalDistance = 0.2f };
                initial.Goals[i] = original + new float3(0, 0, i * 4);
                initial.Positions[i] = initial.Goals[i] + new float3(0, 0, i * 3);
            }
            navigation.PrepareOrbit(initial);
            navigation.Schedule(new StepContext(10, settings), data.Read, data.Preferred, default).Complete();
            Assert.That(navigation.OrbitPhase(0), Is.EqualTo(VolumeOrbitPhase.Joining));
            Assert.That(navigation.OriginalArrivalTick(0), Is.EqualTo(10));
            Assert.That(navigation.OrbitPhase(1), Is.EqualTo(VolumeOrbitPhase.OriginalGoal));
            Assert.That(navigation.OriginalArrivalTick(1), Is.EqualTo(-1));
            Assert.That(data.Read.Goals[0], Is.EqualTo(original));
            Assert.That(navigation.Path(0).Status, Is.EqualTo(VolumePathStatus.Ready));
            Assert.That(math.lengthsq(data.Preferred[0]), Is.GreaterThan(0));

            initial.Positions[0] = navigation.Path(0).Goal;
            int requests = navigation.RequestCount;
            for (int tick = 11; tick <= 20; tick++)
            {
                navigation.Schedule(new StepContext(tick, settings), data.Read, data.Preferred, default).Complete();
                initial.Positions[0] += data.Preferred[0] * settings.FixedDeltaTime;
            }
            Assert.That(navigation.OrbitingCount, Is.EqualTo(1));
            Assert.That(navigation.Path(0).Status, Is.EqualTo(VolumePathStatus.Orbiting));
            Assert.That(navigation.RequestCount, Is.EqualTo(requests));
            var r = initial.Positions[0].xz;
            Assert.That(math.dot(data.Preferred[0].xz, new float2(-r.y, r.x)), Is.GreaterThan(0));
        }

        [Test]
        public void OrbitalBandRejectsObstacleEvenBetweenCandidateEntries()
        {
            var volume = VolumeSettings.Default;
            volume.Resolution = 32;
            var map = VolumeBake.Bake(volume, 0.25f, new[]
            {
                new VolumeBox(new float3(6, 3, 0), new float3(7, 4, 1))
            });
            var orbit = new VolumeOrbitSettings { Enabled = true, Radius = 7, RadialHalfWidth = 2,
                CenterHeight = 4, VerticalHalfWidth = 2, AngularSpeed = 0.2f };
            Assert.Throws<System.ArgumentException>(() => orbit.Validate(map));
        }
    }
}
