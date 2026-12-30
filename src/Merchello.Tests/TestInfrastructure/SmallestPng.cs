namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// A real picture of one red pixel, for tests that upload a photo and do not look at it.
/// </summary>
internal static class SmallestPng
{
    public static byte[] Create() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC");
}
