using Tyr.Common.Data.Ssl.Vision.Geometry;
using Tyr.Common.Dataflow;
using Tyr.Common.Vision.Data;
using Detection = Tyr.Common.Data.Ssl.Vision.Detection;

namespace Tyr.Tests.Vision;

public class StaleCameraTests
{
    private const double FrameTime = 0.01;

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void SilentCamera_IsDropped_AndLiveCamerasKeepTracking(uint cameraCount)
    {
        using var subscriber = Hub.Vision.Subscribe(Mode.Latest);
        var vision = new Tyr.Vision.Vision();

        // every camera sees one robot, whose id is the camera id; camera 0 goes silent after 1 s
        const uint lastFrame = 800;
        for (uint i = 1; i <= lastFrame; i++)
        {
            var frames = new List<Detection.Frame>();
            for (uint camera = i <= 100 ? 0u : 1u; camera < cameraCount; camera++)
                frames.Add(CreateFrame(camera, i));

            vision.Process(frames, []);

            // half a second of silence is not enough to drop it
            if (i == 150)
                Assert.Equal((int)cameraCount, ReadLatest(subscriber).Robots.Count);
        }

        var filtered = ReadLatest(subscriber);
        var expectedIds = Enumerable.Range(1, (int)cameraCount - 1).Select(id => (uint?)id);
        Assert.Equal(expectedIds, filtered.Robots.Select(robot => robot.Id.Id).Order());
        Assert.Equal(CreateFrame(1, lastFrame).CaptureTime, filtered.Timestamp);
    }

    [Fact]
    public void CalibratedCameraWithoutFrames_DoesNotDropLiveCamera()
    {
        using var subscriber = Hub.Vision.Subscribe(Mode.Latest);
        var vision = new Tyr.Vision.Vision();

        vision.Process([CreateFrame(1, 1)], [new CameraCalibration { CameraId = 0 }]);

        var robot = Assert.Single(ReadLatest(subscriber).Robots);
        Assert.Equal(1u, robot.Id.Id);
    }

    private static FilteredFrame ReadLatest(Subscriber<FilteredFrame> subscriber)
    {
        Assert.True(subscriber.Reader.TryRead(out var frame));
        return frame;
    }

    private static Detection.Frame CreateFrame(uint cameraId, uint frameNumber)
    {
        var time = 1000 + frameNumber * FrameTime;
        return new Detection.Frame
        {
            CameraId = cameraId,
            FrameNumber = frameNumber,
            CaptureTimeSeconds = time,
            SentTimeSeconds = time,
            RobotsYellow =
            [
                new Detection.Robot { RobotId = cameraId, X = -3000 + 2000 * cameraId, OrientationRad = 0, Confidence = 1 }
            ]
        };
    }
}
