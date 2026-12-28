using System;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Core.Numerics;
using Weft.Editor.Preview;
using Weft.Editor.Skeletons;
using Weft.Editor.Thumbnails;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The camera of the skeleton's picture, and the joints drawn over it: they are where the renderer puts the model.</summary>
public sealed class SkeletonPictureTests
{
    private static readonly Vector3 s_min = new(-0.5f, 0f, -0.25f);
    private static readonly Vector3 s_max = new(0.5f, 1.8f, 0.25f);

    [Fact]
    public void APointIsInThePictureWhereTheRendererDrawsIt()
    {
        var camera = new OrbitCamera();
        camera.Orbit(0.7f, 0.3f);
        camera.ZoomBy(1.5f);
        ThumbnailView view = camera.View(s_min, s_max);
        Camera renderer = view.ToCamera();
        foreach (Vector3 point in new[] { s_min, s_max, new Vector3(0.2f, 1f, -0.1f), view.Center })
        {
            Assert.True(view.TryProject(point, out Vector2 at));
            var drawn = Vector4.Transform(new Vector4(renderer.WorldToView(new Double3(point.X, point.Y, point.Z)), 1f), renderer.Projection(1f));
            var expected = new Vector2(0.5f + (drawn.X / drawn.W * 0.5f), 0.5f + (drawn.Y / drawn.W * 0.5f)); // the projection has Y down, as Vulkan does
            Assert.True(Vector2.Distance(expected, at) < 1e-4f, $"{point}: {expected} drawn, {at} said");
        }

        Assert.False(view.TryProject(view.Position + (view.Position - view.Center), out _));   // behind the camera
    }

    [Fact]
    public void TheCameraStaysOffThePolesPansWithThePointerAndLooksAtAPoint()
    {
        var camera = new OrbitCamera();
        camera.Orbit(0f, 99f);
        Assert.True(camera.Pitch < MathF.PI / 2f);
        camera.Reset();
        ThumbnailView start = camera.View(s_min, s_max);
        Assert.Equal(ThumbnailFraming.For(s_min, s_max).Position, start.Position, (a, b) => Vector3.Distance(a, b) < 1e-4f);

        // What was under the pointer goes with it.
        camera.Pan(start, new Vector2(0.1f, -0.2f));
        Assert.True(camera.View(s_min, s_max).TryProject(start.Center, out Vector2 moved));
        Assert.True(Vector2.Distance(new Vector2(0.6f, 0.3f), moved) < 1e-3f, $"{moved}");

        var hand = new Vector3(0.5f, 1.2f, 0f);
        camera.LookAt(hand, 0.1f, s_min, s_max);
        ThumbnailView near = camera.View(s_min, s_max);
        Assert.Equal(hand, near.Center, (a, b) => Vector3.Distance(a, b) < 1e-4f);
        Assert.True(Vector3.Distance(near.Position, near.Center) < Vector3.Distance(start.Position, start.Center) * 0.5f);

        // A picture that is twice as high as wide holds as much in its width.
        camera.Reset();
        ThumbnailView tall = camera.View(s_min, s_max, 2f);
        Assert.Equal(2f, Vector3.Distance(tall.Position, tall.Center) / Vector3.Distance(start.Position, start.Center), 3);
        camera.ZoomBy(float.NaN);
        camera.ZoomBy(0f);
        Assert.Equal(1f, camera.Zoom);
    }

    [Fact]
    public void ThePointNearestToThePointerIsPickedAndASocketBeforeItsJoint()
    {
        var skeleton = SkeletonAsset.Parse("<Skeleton version=\"1\"><Joint name=\"a\"/><Joint name=\"b\" parent=\"a\" position=\"0 1 0\"/><Socket name=\"s\" joint=\"b\"/></Skeleton>", "a.wskl");
        ThumbnailView view = ThumbnailFraming.For(s_min, s_max);
        SkeletonOverlay.Point[] points = SkeletonOverlay.PointsOf(skeleton, SkeletonEditorModel.PlacesOf(skeleton, null, []), view, new Vector2(100f, 50f), 400f);
        Assert.Equal(3, points.Length);
        Assert.True(points.All(point => point.Seen));
        Assert.True(points[1].At.Y < points[0].At.Y);
        Assert.Equal(2, SkeletonOverlay.Nearest(points, points[1].At + Vector2.One, 9f));
        Assert.Equal(0, SkeletonOverlay.Nearest(points, points[0].At + new Vector2(5f, 0f), 9f));
        Assert.Equal(-1, SkeletonOverlay.Nearest(points, points[0].At + new Vector2(12f, 0f), 9f));
        Assert.NotEqual(SkeletonOverlay.ColorOf([0f, 1f], 0), SkeletonOverlay.ColorOf([0f, 1f], 1));
    }

    [Fact]
    public void ASphereIsACircleThatTouchesItsSideInThePicture()
    {
        ThumbnailView view = ThumbnailFraming.For(s_min, s_max);
        var corner = new Vector2(100f, 50f);
        Assert.True(SkeletonOverlay.TryCircle(view.Center, 0.2f, view, corner, 400f, out Vector2 at, out float size));
        Assert.Equal(corner + new Vector2(200f), at, (a, b) => Vector2.Distance(a, b) < 0.01f);

        // The line of sight that touches the sphere leans from the axis by the angle whose sine is the radius over the distance.
        float distance = Vector3.Distance(view.Position, view.Center);
        float lean = MathF.Asin(0.2f / distance);
        Assert.True(view.TryProject(view.Center + (view.Axes.Right * MathF.Tan(lean) * distance), out Vector2 side));
        Assert.Equal((side.X - 0.5f) * 400f, size, 2);
        Assert.False(SkeletonOverlay.TryCircle(view.Position, 0.2f, view, corner, 400f, out _, out _));
    }
}
