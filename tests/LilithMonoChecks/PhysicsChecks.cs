#define LILITH_MONO
#nullable enable
using System;
using System.Collections.Generic;

// Test-Physics.ps1 inserts the real plugin methods below. These small doubles
// describe the boundary of the game API, without loading Unity or a player.
public static class LilithPhysicsChecks
{
    internal readonly record struct RectInt(int x, int y, int width, int height)
    {
        public int xMin => x;
        public int yMin => y;
        public int xMax => x + width;
        public int yMax => y + height;
    }
    internal readonly record struct Vector3(float x, float y, float z)
    {
        public static Vector3 operator +(Vector3 a, Vector3 b) => new(a.x + b.x, a.y + b.y, a.z + b.z);
        public static Vector3 operator *(Vector3 a, float scale) => new(a.x * scale, a.y * scale, a.z * scale);
    }
    internal readonly record struct Bounds(Vector3 center, Vector3 size);
    private sealed record Transform(Vector3 position);
    private static class LilithWindow
    {
        public static bool IsReady;
        public static float PixelsPerUnit;
        public static Vector3 DesktopToWorld(float x, float y, float z) =>
            new(3 + x / PixelsPerUnit, 8 - y / PixelsPerUnit, z);
    }
    internal sealed record ActiveWindowCollider(float expectedX, float expectedY, float ground)
    {
        public float GetGroundTopWorldY(float x, float y)
        {
            if (x != expectedX || y != expectedY)
                throw new InvalidOperationException($"Expected centre ({expectedX},{expectedY}), received ({x},{y}).");
            return ground;
        }
    }

    // PLUGIN_METHODS

    public static int Run()
    {
        int count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            ++count;
        }
        var home = new RectInt(0, 0, 1920, 1080);
        var upper = new RectInt(-1600, 4, 1600, 900);
        var lower = new RectInt(-2240, 904, 1280, 720);
        var screens = new[] { lower, home, upper };
        var separated = new[] { home, new RectInt(-700, 0, 600, 800) };
        void Top(string label, RectInt window, RectInt[]? enabled, RectInt? expected)
        {
            var found = TryClipMotionWindowTop(window, home, enabled, out var top);
            Check(found == expected.HasValue && (!found || top == expected),
                $"{label}: found={found}, top={top}, expected={expected}");
        }
        var remote = new RectInt(-2100, 1020, 400, 300);
        Top("lower monitor", remote, screens, remote);
        Top("cross-screen off", remote, null, null);
        Top("empty monitor cache", remote, Array.Empty<RectInt>(), null);
        Top("base monitor only", new(40, 10, 100, 100), null, new(40, 10, 100, 100));
        Top("gap", new(-700, 1200, 400, 100), screens, null);
        Top("partial lower edge", new(-1100, 1200, 300, 150), screens, new(-1100, 1200, 140, 150));
        Top("top outside display", new(-2000, 890, 200, 250), screens, null);
        Top("offset upper edges", new(-200, 2, 400, 100), screens, new(0, 2, 200, 100));
        Top("39 visible rows", new(100, 1041, 200, 100), screens, null);
        Top("40 visible rows", new(100, 1040, 200, 100), screens, new(100, 1040, 200, 40));
        Top("79 visible columns", new(1841, 80, 100, 100), screens, null);
        Top("80 across adjacent screens", new(-40, 80, 80, 100), screens, new(-40, 80, 80, 100));
        Top("two disjoint short strips", new(-150, 200, 200, 100), separated, null);
        Top("longest connected strip", new(-300, 200, 650, 100), separated, new(0, 200, 350, 100));

        Check(IsOnMotionMonitor(remote, home, screens), "Lower monitor should be visible.");
        Check(!IsOnMotionMonitor(remote, home, null), "Disabled screen should be invisible.");
        Check(IsOnMotionMonitor(new(-961, 1060, 90, 90), home, screens), "One column is visible.");
        Check(!IsOnMotionMonitor(new(-960, 1060, 90, 90), home, screens), "Touching edges do not overlap.");
        Check(!IsOnMotionMonitor(new(-500, 1200, 90, 90), home, screens), "Gap in virtual desktop.");

        // The native floor query needs both coordinates, especially at a shared X.
        foreach (var mock in new[] { new ActiveWindowCollider(-12, 2, -1), new(-12, -5, -8), new(7, 3, 0) })
        {
            var bounds = new Bounds(new(mock.expectedX, mock.expectedY, 2), new(1, 3, 0));
            Check(GetMotionGroundTop(mock, bounds) == mock.ground, "Native floor was not passed through.");
        }

        var actor = new Transform(new(1, 2, 7));
        var pixels = new RectInt(-1500, 400, 300, 200);
        LilithWindow.IsReady = false;
        LilithWindow.PixelsPerUnit = 100;
        Check(!TryConvertDesktopRectToWorld(pixels, actor, out _), "Projection before initialization.");
        LilithWindow.IsReady = true;
        Check(TryConvertDesktopRectToWorld(pixels, actor, out var world)
            && world == new Bounds(new(-10.5f, 3, 7), new(3, 2, 0)), "Absolute coordinates or depth lost.");
        foreach (float invalid in new[] { 0f, -1f, float.NaN, float.PositiveInfinity })
        {
            LilithWindow.PixelsPerUnit = invalid;
            Check(!TryConvertDesktopRectToWorld(pixels, actor, out _), $"Accepted invalid scale {invalid}.");
        }
        return count;
    }
}
