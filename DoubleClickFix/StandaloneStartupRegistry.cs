using Microsoft.Win32;

namespace DoubleClickFix;

internal class StandaloneStartupRegistry(ILogger Logger) : IStartupRegistry {
	private const string RegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
	private const string RegistryKey = @"DoubleClickFix";

	private readonly string registryValue = Environment.ProcessPath!;

	public bool IsRegistered() {
		try {
			using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
			var value = key!.GetValue(RegistryKey, null);
			return value != null && (string)value == registryValue;
		} catch (Exception ex) {
			Logger.Log($"Error: {ex}");
			return false;
		}
	}

	// Register/Unregister always act on the registry instead of a cached state, so e.g. a stale
	// Run entry pointing to a previous exe location is still overwritten or removed.
	public bool Register() {
		try {
			using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, true);
			key!.SetValue(RegistryKey, registryValue, RegistryValueKind.String);
		} catch (Exception ex) {
			Logger.Log($"Error: {ex}");
			return false;
		}
		return true;
	}
	public bool Unregister() {
		try {
			using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, true);
			key!.DeleteValue(RegistryKey, false);
		} catch (Exception ex) {
			Logger.Log($"Error: {ex}");
			return false;
		}
		return true;
	}
}
