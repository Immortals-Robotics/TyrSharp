using System.Numerics;
using Tyr.Common.Config;
using Tyr.Common.Data.Ssl.Vision.Geometry;
using Tyr.Common.Dataflow;
using Tyr.Common.Time;
using Tyr.Common.Vision.Data;
using Tyr.Vision.Data;
using Tyr.Vision.Tracking;
using Tyr.Vision.Util;

namespace Tyr.Vision;

[Configurable]
public sealed partial class Vision
{
    [ConfigEntry] private static partial DeltaTime CameraTooOldTime { get; set; } = DeltaTime.FromSeconds(1f);
    [ConfigEntry("Ignore incoming vision detections on the selected half of the field", StorageType.User)]
    private static partial IgnoreVisionHalf IgnoredHalf { get; set; } = IgnoreVisionHalf.None;

    public static FieldSize FieldSize { get; set; } = FieldSize.Default;

    private FilteredFrame _lastFilteredFrame = new();

    private BallHelpers _ballHelpers = new();

    private readonly Dictionary<uint, Camera> _cameras = [];

    private readonly BallMerger _ballMerger = new();
    private readonly RobotMerger _robotMerger = new();

    // kept separately from the cameras, so that dropping a camera doesn't lose its calibration
    private readonly Dictionary<uint, CameraCalibration>
        _cameraCalibrations = new(2); // 2 cameras are being used normally

    private Camera GetOrCreateCamera(uint id)
    {
        if (_cameras.TryGetValue(id, out var camera)) return camera;

        camera = new Camera(id);
        if (_cameraCalibrations.TryGetValue(id, out var calibration)) camera.Calibration = calibration;
        _cameras.Add(id, camera);

        return camera;
    }

    /// Processes the latest batch of detection frames, calibrations, and field size.
    /// This method should be called once per tick.
    internal void Process(
        IReadOnlyList<Detection.Frame> frames,
        IReadOnlyList<CameraCalibration> calibrations)
    {
        foreach (var calibration in calibrations)
        {
            _cameraCalibrations[calibration.CameraId] = calibration;
            if (_cameras.TryGetValue(calibration.CameraId, out var camera)) camera.Calibration = calibration;
        }

        foreach (var detection in frames)
        {
            var filteredDetection = DetectionFrameFilter.ApplyIgnoredHalf(detection, IgnoredHalf);
            var camera = GetOrCreateCamera(detection.CameraId);
            camera.OnFrame(filteredDetection, _lastFilteredFrame);
        }

        // remove cameras that have fallen behind the newest one
        if (_cameras.Count > 0)
        {
            var newestTimestamp = _cameras.Values.Max(camera => camera.Timestamp);
            _cameras.RemoveAll((_, camera) =>
                newestTimestamp - camera.Timestamp > CameraTooOldTime);
        }

        var frame = GenerateFilteredFrame();
        Hub.Vision.Publish(frame);

        foreach (var camera in _cameras.Values)
        {
            camera.DrawDebug(frame.Timestamp);
        }

        DrawFilteredFrame(frame);

        _lastFilteredFrame = frame;
    }

    private FilteredFrame GenerateFilteredFrame()
    {
        var timestamp = _cameras.Count > 0
            ? _cameras.Values.Select(camera => camera.Timestamp).Max()
            : Timestamp.Zero;

        // prevent negative delta time
        timestamp = Timestamp.Max(_lastFilteredFrame.Timestamp, timestamp);

        var robots = _robotMerger.Process(_cameras.Values, timestamp);

        var mergedBall = _ballMerger.Process(_cameras.Values, timestamp, _lastFilteredFrame.Ball);

        var kick = _ballHelpers.DetectKick(mergedBall, robots);

        if (kick != null)
        {
            var kickDirection = kick.GetKickDirection();

            DrawDetectedKick(kick, kickDirection);
            Log.ZLogDebug(
                $"Detected kick by {kick.RobotId} at {kick.KickPosition}, dir: {kickDirection}, ts: {kick.Timestamp.Seconds:F3}, fast: {kick.IsFastDetection}");
        }

        var kickEstimatorsUpdateResult =
            _ballHelpers.KickEstimators.Process(
                kick,
                mergedBall,
                robots,
                _cameraCalibrations,
                timestamp,
                _lastFilteredFrame.Ball);

        var bestKickFitResult = kickEstimatorsUpdateResult.BestFitResult;

        FilteredBall ball;
        if (mergedBall == null)
        {
            ball = new FilteredBall
            {
                Timestamp = timestamp,
                LastVisibleTimestamp = _lastFilteredFrame.Ball.LastVisibleTimestamp,
                State = new BallState
                {
                    Position3D = _lastFilteredFrame.Ball.State.Position3D,
                    Velocity = Vector3.Zero,
                    Acceleration = Vector3.Zero,
                    SpinRadians = Vector2.Zero
                }
            };
        }
        else
        {
            var lastVisibleTimestamp = mergedBall.Value.LatestRawBall?.CaptureTimestamp
                                       ?? _lastFilteredFrame.Ball.LastVisibleTimestamp;

            if (bestKickFitResult != null)
            {
                var stateNow = bestKickFitResult.GetState(timestamp);
                var position3D = stateNow.IsChipped
                    ? stateNow.Position3D
                    : mergedBall.Value.Position.Xyz();

                ball = new FilteredBall
                {
                    Timestamp = timestamp,
                    LastVisibleTimestamp = lastVisibleTimestamp,
                    State = stateNow with
                    {
                        Position3D = position3D
                    }
                };
            }
            else
            {
                ball = new FilteredBall
                {
                    Timestamp = timestamp,
                    LastVisibleTimestamp = lastVisibleTimestamp,
                    State = new BallState
                    {
                        Position3D = mergedBall.Value.Position.Xyz(),
                        Velocity = mergedBall.Value.Velocity.Xyz(),
                        Acceleration = mergedBall.Value.Velocity
                            .WithLength(-BallParameters.AccelerationRoll)
                            .Xyz(),
                        SpinRadians = mergedBall.Value.Velocity / BallParameters.Radius
                    }
                };
            }
        }


        var frame = new FilteredFrame()
        {
            Id = _lastFilteredFrame.Id + 1,
            Timestamp = timestamp,
            Ball = ball,
            Robots = robots,
        };
        return frame;
    }
}
