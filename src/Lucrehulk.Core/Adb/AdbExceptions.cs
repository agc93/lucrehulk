namespace Lucrehulk.Core.Adb;

/// <summary>An adb FAIL reply that does not mean the device is unavailable (for example a refused request).</summary>
public class AdbException(string message) : Exception(message);

/// <summary>The device is not found, offline or unauthorized, so the call cannot run.</summary>
public sealed class AdbDeviceUnavailableException(string message) : InvalidOperationException(message);
