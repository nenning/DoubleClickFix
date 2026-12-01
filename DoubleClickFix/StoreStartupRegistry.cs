using Windows.ApplicationModel;

namespace DoubleClickFix;

internal class StoreStartupRegistry(ILogger Logger) : IStartupRegistry {
	public bool IsRegistered() {
		try {
			var task = GetStartupTask();
			if (task == null) {
				Logger.Log("Startup task not found.");
			}
			return task?.State == StartupTaskState.Enabled;
		} catch (Exception ex) {
			Logger.Log($"Error: {ex}");
			return false;
		}
	}

	private static StartupTask? GetStartupTask() {
		var tasks = StartupTask.GetForCurrentPackageAsync().GetAwaiter().GetResult();
		return tasks.Count > 0 ? tasks[0] : null;
	}

	// Register/Unregister always query the actual StartupTask state instead of a cached flag.
	public bool Register() {
		try {
			var task = GetStartupTask();
			if (task == null) {
				Logger.Log("Startup task not found.");
				return false;
			}
			if (task.State != StartupTaskState.Enabled) {
				var result = task.RequestEnableAsync().GetAwaiter().GetResult();
				if (result != StartupTaskState.Enabled) {
					Logger.Log("Startup task not enabled.");
					return false;
				}
			}
		} catch (Exception ex) {
			Logger.Log($"Error: {ex}");
			return false;
		}
		return true;
	}
	public bool Unregister() {
		try {
			var task = GetStartupTask();
			if (task == null) {
				Logger.Log("Startup task not found.");
				return false;
			}
			if (task.State == StartupTaskState.Enabled) {
				task.Disable();
			}
		} catch (Exception ex) {
			Logger.Log($"Error: {ex}");
			return false;
		}
		return true;
	}
}
