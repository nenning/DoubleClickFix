using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using DoubleClickFix.Properties;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;
namespace DoubleClickFix;

internal partial class InteractiveForm : Form {
	private readonly IStartupRegistry startup;
	private readonly ISettings settings;
	private readonly Logger logger;
	private readonly MouseHook mouseHook;
	private readonly System.Windows.Forms.Timer debounceTimer;
	private readonly System.Windows.Forms.Timer wheelResetTimer;
	private readonly System.Windows.Forms.Timer saveTimer;
	private bool suppressNextShow;
	// True from construction until ShowFromTray() legitimately reveals the window.
	// Guards against a runtime DPI-bounds recalculation (PerMonitorV2) sneaking a
	// WS_VISIBLE onto the handle that was deliberately created hidden.
	private bool blockShowWhileHidden;
	private Icon? currentFormIcon;
	private Icon? currentTrayIcon;
	private bool isNotifyIconDisposed;
	private readonly bool isStore;
	internal string? RestartArgs { get; private set; }
	// Startup registration runs on a background thread; Program waits for it after the
	// message loop ends so exiting/restarting early can't kill it halfway through.
	internal Task PendingStartupOperation { get; private set; } = Task.CompletedTask;
	private string[] sortedLanguageCodes = [];

	private static readonly (string Code, string NativeName, string Flag)[] allLanguages = [
		("en",    "English",            "🇺🇸"),
		("ar",    "العربية",            "🇪🇬"),
		("bn",    "বাংলা",              "🇧🇩"),
		("de",    "Deutsch",            "🇩🇪"),
		("es",    "Español",            "🇪🇸"),
		("fil",   "Filipino",           "🇵🇭"),
		("fr",    "Français",           "🇫🇷"),
		("hi",    "हिन्दी",             "🇮🇳"),
		("id",    "Bahasa Indonesia",   "🇮🇩"),
		("it",    "Italiano",           "🇮🇹"),
		("kk",    "Қазақша",            "🇰🇿"),
		("ko",    "한국어",              "🇰🇷"),
		("ms",    "Bahasa Melayu",      "🇸🇬"),
		("pt-BR", "Português (Brasil)", "🇧🇷"),
		("ru",    "Русский",            "🇷🇺"),
		("th",    "ภาษาไทย",            "🇹🇭"),
		("tr",    "Türkçe",             "🇹🇷"),
		("uk",    "Українська",         "🇺🇦"),
		("vi",    "Tiếng Việt",         "🇻🇳"),
		("zh-CN", "中文(简体)",          "🇨🇳"),
		("zh-TW", "繁體中文",            "🇹🇼"),
	];

	public InteractiveForm(IStartupRegistry startup, ISettings settings, Logger logger, MouseHook mouseHook, string version, bool isStore = false) {
		this.startup = startup;
		this.settings = settings;
		this.logger = logger;
		this.mouseHook = mouseHook;
		InitializeComponent();
		bool isDark = NativeMethods.IsDarkMode(settings.ColorMode);
		updateLinkLabel.Text = string.Empty;
		updateLinkLabel.Visible = false;
		if (isDark) {
			updateLinkLabel.LinkColor = Color.DeepSkyBlue;
		}

		updateLinkLabel.LinkClicked += (s, e) => {
			try {
				Process.Start(new ProcessStartInfo(
					"https://github.com/nenning/DoubleClickFix/releases") { UseShellExecute = true });
			} catch { }
		};
		descriptionTextBox.Text = descriptionTextBox.Text.Replace("\n", "\r\n");
		RefreshAppIcon();
		pictureBox1.Image = isDark
			? Properties.Resources.new_dark
			: Properties.Resources.new_bright;
		delayTextBox.ReadOnly = true;
		if (isDark) {
			gitLinkLabel.LinkColor = Color.DeepSkyBlue;
		}

		debounceTimer = new() {
			Interval = 100
		};
		debounceTimer.Tick += OnDebounceTimerTick;
		components!.Add(debounceTimer);

		wheelResetTimer = new() {
			Interval = 500
		};
		wheelResetTimer.Tick += (s, args) => {
			wheel.BackColor = Color.Transparent;
			wheelResetTimer.Stop();
		};
		components!.Add(wheelResetTimer);

		saveTimer = new() { Interval = 200 };
		saveTimer.Tick += (s, args) => {
			settings.Save();
			saveTimer.Stop();
		};
		components!.Add(saveTimer);
		settings.RegisterSettingsChangedListener(() => { saveTimer.Stop(); saveTimer.Start(); });

		this.FormClosing += OnFormClosing;
		this.runAtStartupCheckBox.Checked = false;
		// disabled until the initial state is loaded so register/unregister calls never overlap
		this.runAtStartupCheckBox.Enabled = false;
		this.runAtStartupCheckBox.CheckedChanged += OnRunAtStartupCheckBoxChanged;
		_ = LoadStartupRegistryStateAsync();
		this.useMinDelayCheckBox.Checked = settings.MinDelay >= 0;

		this.remoteDesktopCheckBox.Checked = settings.IsRemoteDesktopDetectionEnabled;

		bool fixDragging = settings.IsDragCorrectionEnabled;
		this.fixDraggingCheckBox.Checked = fixDragging;
		this.dragStartDelayTextBox.Enabled = fixDragging;
		this.dragEndDelayTextBox.Enabled = fixDragging;
		this.dragStartDelayTextBox.Text = fixDragging ? settings.DragStartTimeMilliseconds.ToString() : string.Empty;
		this.dragEndDelayTextBox.Text = fixDragging ? settings.DragStopTimeMilliseconds.ToString() : string.Empty;

		groupBoxDevice.Text = Resources.CurrentDevice;
		ignoreCurrentDeviceCheckBox.Text = Resources.IgnoreCurrentDevice;
		UpdateIgnoreDeviceControls();
		mouseHook.CurrentDeviceChanged += () => {
			if (InvokeRequired) {
				BeginInvoke(UpdateIgnoreDeviceControls);
			} else {
				UpdateIgnoreDeviceControls();
			}
		};
		logger.AddGuiLogger(text => Log(text));
		SetupTestArea();
		this.versionLabel.Text = version;
		this.mouseButtonComboBox.SelectedIndex = 0;
		suppressNextShow = !settings.IsInteractive;
		blockShowWhileHidden = suppressNextShow;

		themeComboBox.Items.AddRange([Resources.ThemeSystem, Resources.ThemeLight, Resources.ThemeDark]);
		themeComboBox.SelectedIndex = settings.ColorMode switch {
			ColorMode.Light => 1,
			ColorMode.Dark => 2,
			_ => 0
		};
		themeComboBox.SelectedIndexChanged += OnThemeChanged;

		languageComboBox.SelectedIndexChanged -= OnLanguageChanged;
		PopulateLanguages(settings.Language);
		int langIndex = Array.IndexOf(sortedLanguageCodes, settings.Language);
		languageComboBox.SelectedIndex = langIndex >= 0 ? langIndex : 0;
		languageComboBox.SelectedIndexChanged += OnLanguageChanged;

		this.isStore = isStore;
		if (!isStore) {
			System.Windows.Forms.Timer updateTimer = new System.Windows.Forms.Timer(components) { Interval = 5000 };
			updateTimer.Tick += async (s, e) => {
				updateTimer.Stop();
				await CheckForUpdateAsync();
			};
			updateTimer.Start();
		}

	}

	protected override CreateParams CreateParams {
		get {
			var cp = base.CreateParams;
			if (settings == null || !settings.IsInteractive) {
				cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW;
			}

			return cp;
		}
	}

	protected override void OnHandleCreated(EventArgs e) {
		base.OnHandleCreated(e);
		NativeMethods.ApplyDarkTitleBar(Handle, settings.ColorMode);
	}

	protected override void SetVisibleCore(bool value) {
		if (value && suppressNextShow) {
			suppressNextShow = false;
			if (!IsHandleCreated) {
				CreateHandle();
			}

			return;
		}
		base.SetVisibleCore(value);
	}

	protected override void WndProc(ref Message m) {
		if (m.Msg == NativeMethods.WM_WINDOWPOSCHANGING && blockShowWhileHidden) {
			var pos = Marshal.PtrToStructure<NativeMethods.WINDOWPOS>(m.LParam);
			if ((pos.flags & NativeMethods.SWP_SHOWWINDOW) != 0) {
				pos.flags &= ~NativeMethods.SWP_SHOWWINDOW;
				Marshal.StructureToPtr(pos, m.LParam, false);
			}
		}

		base.WndProc(ref m);

		if (m.Msg == NativeMethods.WM_SHOWME) {
			ShowFromTray();
		} else if (m.Msg == NativeMethods.WM_DPICHANGED) {
			// Run after base.WndProc: WinForms' own DPI-change handling (icon rescale
			// included) runs first, then we re-apply our icon so we have the last word
			// instead of racing whatever it does internally.
			RefreshAppIcon();
		}
	}

	// Properties.Resources.AppIcon is a cached singleton from the ResourceManager: reassigning
	// it to Icon/notifyIcon.Icon is a same-reference no-op for the setters, so the shell never
	// sees a change. Cloning gives each call a distinct Icon (and native HICON), and toggling
	// notifyIcon.Visible forces a full NIM_DELETE+NIM_ADD instead of a NIM_MODIFY the shell can
	// ignore. Together these work around a long-standing shell bug where the taskbar/tray icon
	// reverts to a generic icon after repeated DPI changes.
	private void RefreshAppIcon() {
		var oldFormIcon = currentFormIcon;
		currentFormIcon = CloneAppIcon();
		Icon = currentFormIcon;
		oldFormIcon?.Dispose();

		// a DPI change can still arrive after the tray icon was removed during shutdown/restart;
		// touching it then would re-add a ghost icon to the tray
		if (isNotifyIconDisposed) {
			return;
		}

		var oldTrayIcon = currentTrayIcon;
		currentTrayIcon = CloneAppIcon();
		notifyIcon.Icon = currentTrayIcon;
		notifyIcon.Visible = false;
		notifyIcon.Visible = true;
		oldTrayIcon?.Dispose();
	}

	private void DisposeNotifyIcon() {
		if (isNotifyIconDisposed) {
			return;
		}

		isNotifyIconDisposed = true;
		notifyIcon.Visible = false;
		notifyIcon.Dispose();
	}

	private static Icon CloneAppIcon() {
		using MemoryStream ms = new();
		Properties.Resources.AppIcon.Save(ms);
		ms.Position = 0;
		return new Icon(ms);
	}

	internal void ShowFromTray() {
		blockShowWhileHidden = false;
		var extendedStyle = NativeMethods.GetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE);
		_ = NativeMethods.SetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE, extendedStyle & ~NativeMethods.WS_EX_TOOLWINDOW);

		Show();
		WindowState = FormWindowState.Normal;
		NativeMethods.SetForegroundWindow(Handle);
		Activate();
		BringToFront();
		EnsureLogAtEnd();
	}

	protected override void OnActivated(EventArgs e) {
		base.OnActivated(e);
		EnsureLogAtEnd();
	}

	private void EnsureLogAtEnd() {
		if (logTextBox.IsDisposed) {
			return;
		}

		logTextBox.SelectionStart = logTextBox.TextLength;
		logTextBox.SelectionLength = 0;
		logTextBox.ScrollToCaret();
	}
	private void SetupTestArea() {
		CheckBox[] testButtons = [left, right, middle, x1, x2, wheel];
		foreach (var cb in testButtons) {
			cb.AutoCheck = false;
			cb.MouseDown += OnTestMouseDown;
			cb.MouseUp += OnTestMouseUp;
			cb.MouseWheel += OnTestMouseWheel;
		}

		pictureBox1.MouseDown += OnTestMouseDown;
		pictureBox1.MouseUp += OnTestMouseUp;
		pictureBox1.MouseWheel += OnTestMouseWheel;
		richTextBox1.MouseDown += OnTestMouseDown;
		richTextBox1.MouseUp += OnTestMouseUp;
		richTextBox1.MouseWheel += OnTestMouseWheel;
		OnHideTestControls(this, EventArgs.Empty);
	}

	private void OnTestMouseWheel(object? sender, MouseEventArgs e) {
		wheel.BackColor = Color.Red;
		wheelResetTimer.Stop();
		wheelResetTimer.Start();
	}

	private void OnTestMouseDown(object? sender, MouseEventArgs e) {
		switch (e.Button) {
			case MouseButtons.Left:
				left.BackColor = Color.Red;
				break;
			case MouseButtons.Right:
				right.BackColor = Color.Red;
				break;
			case MouseButtons.Middle:
				middle.BackColor = Color.Red;
				break;
			case MouseButtons.XButton1:
				x1.BackColor = Color.Red;
				break;
			case MouseButtons.XButton2:
				x2.BackColor = Color.Red;
				break;
		}
	}

	private void OnTestMouseUp(object? sender, MouseEventArgs e) {
		switch (e.Button) {
			case MouseButtons.Left:
				left.BackColor = Color.Transparent;
				break;
			case MouseButtons.Right:
				right.BackColor = Color.Transparent;
				break;
			case MouseButtons.Middle:
				middle.BackColor = Color.Transparent;
				break;
			case MouseButtons.XButton1:
				x1.BackColor = Color.Transparent;
				break;
			case MouseButtons.XButton2:
				x2.BackColor = Color.Transparent;
				break;
		}
	}

	// Startup registry calls can block (the Store variant waits synchronously on WinRT async
	// operations), so they run on the thread pool: the UI thread also services the mouse hook,
	// and stalling it lags the cursor and can make Windows silently remove the hook.
	private async Task LoadStartupRegistryStateAsync() {
		bool registerOnFirstStart = settings.IsFirstAppStart;
		var task = Task.Run(() => {
			if (registerOnFirstStart) {
				startup.Register();
			}
			// re-read the actual state rather than trusting Register()'s result
			return startup.IsRegistered();
		});
		PendingStartupOperation = task;
		bool registered = await task;
		if (!IsDisposed) {
			runAtStartupCheckBox.CheckedChanged -= OnRunAtStartupCheckBoxChanged;
			runAtStartupCheckBox.Checked = registered;
			runAtStartupCheckBox.CheckedChanged += OnRunAtStartupCheckBoxChanged;
			runAtStartupCheckBox.Enabled = true;
		}
	}

	private void Log(string message) {
		if (!IsDisposed) {
			logTextBox.AppendText(message + Environment.NewLine);
		}
	}

	private void OnFormClosing(object? sender, FormClosingEventArgs e) {
		if (e.CloseReason == CloseReason.UserClosing) {
			if (!mouseHook.IsInstalled) {
				DisposeNotifyIcon();
				return;
			}
			e.Cancel = true;
			HideWindow();
		}
	}

	private void HideWindow() {
		Hide();
		var extendedStyle = NativeMethods.GetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE);
		_ = NativeMethods.SetWindowLong(this.Handle, NativeMethods.GWL_EXSTYLE, extendedStyle | NativeMethods.WS_EX_TOOLWINDOW);
	}

	private void OnResetButtonClicked(object? sender, EventArgs e) {
		settings.Reset();
		settings.Save();

		useMinDelayCheckBox.Checked = settings.MinDelay >= 0;
		remoteDesktopCheckBox.Checked = settings.IsRemoteDesktopDetectionEnabled;

		bool fixDragging = settings.IsDragCorrectionEnabled;
		fixDraggingCheckBox.Checked = fixDragging;
		dragStartDelayTextBox.Enabled = fixDragging;
		dragEndDelayTextBox.Enabled = fixDragging;
		dragStartDelayTextBox.Text = fixDragging ? settings.DragStartTimeMilliseconds.ToString() : string.Empty;
		dragEndDelayTextBox.Text = fixDragging ? settings.DragStopTimeMilliseconds.ToString() : string.Empty;

		UpdateIgnoreDeviceControls();
		OnSelectedMouseButtonChanged(this, EventArgs.Empty);
	}

	private async void OnRunAtStartupCheckBoxChanged(object? sender, EventArgs e) {
		bool register = runAtStartupCheckBox.Checked;
		runAtStartupCheckBox.Enabled = false;
		try {
			var task = Task.Run(() => register ? startup.Register() : startup.Unregister());
			PendingStartupOperation = task;
			bool success = await task;
			Log(success ? Resources.SettingsSaved : Resources.WritingRegistryFailed);
			if (!success && !IsDisposed) {
				// revert so the checkbox doesn't claim a state that wasn't applied
				runAtStartupCheckBox.CheckedChanged -= OnRunAtStartupCheckBoxChanged;
				runAtStartupCheckBox.Checked = !register;
				runAtStartupCheckBox.CheckedChanged += OnRunAtStartupCheckBoxChanged;
			}
		} finally {
			if (!IsDisposed) {
				runAtStartupCheckBox.Enabled = true;
			}
		}
	}

	private void OnLogTextBoxChanged(object? sender, EventArgs e) {
		if (logTextBox.TextLength > logTextBox.MaxLength - 1000) {
			logTextBox.Clear();
		}
	}

	private void OnNotifyIconDoubleClick(object? sender, MouseEventArgs e) => ShowFromTray();

	private void OnShowUiMenuClick(object? sender, EventArgs e) => ShowFromTray();

	protected override void OnVisibleChanged(EventArgs e) {
		base.OnVisibleChanged(e);
		logger.IsAppVisible = this.Visible;
	}

	private void OnExitMenuClick(object? sender, EventArgs e) {
		// make sure the icon is removed from the system tray
		DisposeNotifyIcon();
		Application.Exit();
	}

	private void OnSelectedMouseButtonChanged(object sender, EventArgs e) {
		int threshold = -1;
		var index = mouseButtonComboBox.SelectedIndex;
		switch (index) {
			case 0:
				threshold = settings.LeftThreshold;
				break;
			case 1:
				threshold = settings.RightThreshold;
				break;
			case 2:
				threshold = settings.MiddleThreshold;
				break;
			case 3:
				threshold = settings.X1Threshold;
				break;
			case 4:
				threshold = settings.X2Threshold;
				break;
			case 5:
				threshold = settings.WheelThreshold;
				break;
		}
		buttonEnabledCheckBox.Checked = threshold >= 0;
		thresholdSlider.Value = threshold;
	}

	private void OnShowTestControls(object sender, EventArgs e) {
		left.Show();
		right.Show();
		middle.Show();
		x1.Show();
		x2.Show();
		wheel.Show();
		left.Checked = settings.LeftThreshold >= 0;
		right.Checked = settings.RightThreshold >= 0;
		middle.Checked = settings.MiddleThreshold >= 0;
		x1.Checked = settings.X1Threshold >= 0;
		x2.Checked = settings.X2Threshold >= 0;
		wheel.Checked = settings.WheelThreshold >= 0;
	}

	private void OnHideTestControls(object sender, EventArgs e) {
		left.Hide();
		right.Hide();
		middle.Hide();
		x1.Hide();
		x2.Hide();
		wheel.Hide();
		pictureBox1.Invalidate();
	}

	private void OnThresholdValueChanged(object sender, EventArgs e) {
		this.delayTextBox.Text = thresholdSlider.Value.ToString();
		bool enabled = thresholdSlider.Value >= 0;
		if (enabled != buttonEnabledCheckBox.Checked) {
			buttonEnabledCheckBox.Checked = enabled;
		}
		ResetDebounceTimer();
	}

	private void ResetDebounceTimer() {
		// Restart the debounce timer whenever the TrackBar value changes
		debounceTimer.Stop();
		debounceTimer.Start();
	}

	private void OnDebounceTimerTick(object? sender, EventArgs e) {
		UpdateSettings();
		debounceTimer.Stop();
	}

	private void UpdateSettings() {
		int threshold = thresholdSlider.Value;
		switch (mouseButtonComboBox.SelectedIndex) {
			case 0:
				settings.LeftThreshold = threshold;
				break;
			case 1:
				settings.RightThreshold = threshold;
				break;
			case 2:
				settings.MiddleThreshold = threshold;
				break;
			case 3:
				settings.X1Threshold = threshold;
				break;
			case 4:
				settings.X2Threshold = threshold;
				break;
			case 5:
				settings.WheelThreshold = threshold;
				break;
		}
	}

	private void OnButtonEnabledCheckedChanged(object sender, EventArgs e) {
		if (!buttonEnabledCheckBox.Checked) {
			thresholdSlider.Value = -1;
		} else {
			if (buttonEnabledCheckBox.Focused) {
				thresholdSlider.Value = 50;
			}
		}
	}

	private void UseMinDelayCheckBoxCheckedChanged(object sender, EventArgs e) => settings.MinDelay = useMinDelayCheckBox.Checked ? 0 : -1;

	private void OnRemoteDesktopCheckBoxChanged(object sender, EventArgs e) => settings.IsRemoteDesktopDetectionEnabled = remoteDesktopCheckBox.Checked;

	private void UpdateIgnoreDeviceControls() {
		var path = mouseHook.CurrentDevicePath;
		currentDeviceLabel.Text = FormatDevicePath(path);
		ignoreCurrentDeviceCheckBox.Enabled = path != null;
		ignoreCurrentDeviceCheckBox.CheckedChanged -= OnIgnoreCurrentDeviceCheckBoxChanged;
		ignoreCurrentDeviceCheckBox.Checked = path != null && settings.IgnoredDevicePaths.Contains(path);
		ignoreCurrentDeviceCheckBox.CheckedChanged += OnIgnoreCurrentDeviceCheckBoxChanged;
	}

	private static string FormatDevicePath(string? path) {
		if (path == null) {
			return "–";
		}

		var parts = path.Split('#');
		return parts.Length > 1 ? parts[1] : path;
	}

	private void OnIgnoreCurrentDeviceCheckBoxChanged(object? sender, EventArgs e) {
		var path = mouseHook.CurrentDevicePath;
		if (path == null) {
			return;
		}

		if (ignoreCurrentDeviceCheckBox.Checked) {
			settings.AddIgnoredDevice(path);
		} else {
			settings.RemoveIgnoredDevice(path);
		}
	}

	private void OnFixDraggingCheckBoxChanged(object sender, EventArgs e) {
		this.dragStartDelayTextBox.Enabled = fixDraggingCheckBox.Checked;
		this.dragEndDelayTextBox.Enabled = fixDraggingCheckBox.Checked;
		if (fixDraggingCheckBox.Checked) {
			if (settings.DragStartTimeMilliseconds < 0) {
				settings.DragStartTimeMilliseconds = 1000;
			}

			if (settings.DragStopTimeMilliseconds < 0) {
				settings.DragStopTimeMilliseconds = 150;
			}

			this.dragStartDelayTextBox.Text = settings.DragStartTimeMilliseconds.ToString(CultureInfo.InvariantCulture);
			this.dragEndDelayTextBox.Text = settings.DragStopTimeMilliseconds.ToString(CultureInfo.InvariantCulture);
		} else {
			settings.DragStartTimeMilliseconds = -1;
			settings.DragStopTimeMilliseconds = -1;
			this.dragStartDelayTextBox.Text = "";
			this.dragEndDelayTextBox.Text = "";
		}
	}

	private void OnDragStartDelayTextChanged(object sender, EventArgs e) {
		if (!fixDraggingCheckBox.Checked && string.IsNullOrWhiteSpace(dragStartDelayTextBox.Text)) {
			return;
		}

		if (int.TryParse(dragStartDelayTextBox.Text.Trim(), CultureInfo.InvariantCulture, out int value)) {
			settings.DragStartTimeMilliseconds = value;
		}
	}

	private void OnDragStopDelayTextChanged(object sender, EventArgs e) {
		if (!fixDraggingCheckBox.Checked && string.IsNullOrWhiteSpace(dragEndDelayTextBox.Text)) {
			return;
		}

		if (int.TryParse(dragEndDelayTextBox.Text.Trim(), CultureInfo.InvariantCulture, out int value)) {
			settings.DragStopTimeMilliseconds = value;
		}
	}

	private void OnGitLinkLabelClicked(object sender, LinkLabelLinkClickedEventArgs e) {
		try {
			ProcessStartInfo info = new(@"https://github.com/nenning/DoubleClickFix") {
				UseShellExecute = true
			};
			Process.Start(info);
		} catch {
			Log(@"Failed to open https://github.com/nenning/DoubleClickFix");
		}
	}

	private void PopulateLanguages(string currentCode) {
		string effectiveCurrent = string.IsNullOrWhiteSpace(currentCode) ? "en" : currentCode;
		var sorted = allLanguages
			.OrderBy(x => x.Code == effectiveCurrent ? 0 : x.Code == "en" ? 1 : 2)
			.ThenBy(x => x.NativeName, StringComparer.Ordinal)
			.ToArray();
		sortedLanguageCodes = [.. sorted.Select(x => x.Code)];
		languageComboBox.Items.Clear();
		foreach (var (_, nativeName, flag) in sorted) {
			languageComboBox.Items.Add($"{flag} {nativeName}");
		}
	}

	private void OnLanguageChanged(object? sender, EventArgs e) {
		int index = languageComboBox.SelectedIndex;
		if (index < 0 || index >= sortedLanguageCodes.Length) {
			return;
		}

		string selectedCode = sortedLanguageCodes[index];
		if (selectedCode == settings.Language) {
			return;
		}

		settings.Language = selectedCode;
		settings.Save();
		RestartArgs = $"-interactive -bounds {Left},{Top},{Width},{Height}";
		DisposeNotifyIcon();
		Application.Exit();
	}

	private void OnThemeChanged(object? sender, EventArgs e) {
		ColorMode[] modes = [ColorMode.System, ColorMode.Light, ColorMode.Dark];
		int index = themeComboBox.SelectedIndex;
		if (index < 0 || index >= modes.Length) {
			return;
		}

		ColorMode selected = modes[index];
		if (selected == settings.ColorMode) {
			return;
		}

		settings.ColorMode = selected;
		settings.Save();
		RestartArgs = $"-interactive -bounds {Left},{Top},{Width},{Height}";
		DisposeNotifyIcon();
		Application.Exit();
	}

	protected override void OnShown(EventArgs e) {
		base.OnShown(e);
		// Safety net: at high DPI on startup, Load may run before WinForms finalizes
		// DPI scaling. By OnShown the form has its final scaled size, so re-clamp here.
		ClampToWorkingArea();
		if (settings.IsInteractive) {
			WindowState = FormWindowState.Normal;
			Activate();
			BringToFront();
			EnsureLogAtEnd();
		}
	}

	private void InteractiveForm_Load(object sender, EventArgs e) {
		if (settings.RestartBounds is Rectangle b) {
			SetBounds(b.X, b.Y, b.Width, b.Height);
		}
		ClampToWorkingArea();
	}

	private void ClampToWorkingArea() {
		var wa = Screen.FromControl(this).WorkingArea;
		int newWidth = Math.Min(Width, wa.Width);
		int newHeight = Math.Min(Height, wa.Height);
		int newLeft = Left;
		int newTop = Top;
		if (newLeft + newWidth > wa.Right) {
			newLeft = wa.Right - newWidth;
		}
		if (newTop + newHeight > wa.Bottom) {
			newTop = wa.Bottom - newHeight;
		}
		if (newLeft < wa.Left) {
			newLeft = wa.Left;
		}
		if (newTop < wa.Top) {
			newTop = wa.Top;
		}
		if (newLeft != Left || newTop != Top || newWidth != Width || newHeight != Height) {
			SetBounds(newLeft, newTop, newWidth, newHeight);
		}
	}

	private async Task CheckForUpdateAsync() {
		try {
			using HttpClient client = new();
			client.DefaultRequestHeaders.UserAgent.ParseAdd("DoubleClickFix");
			var json = await client.GetStringAsync(
				"https://api.github.com/repos/nenning/DoubleClickFix/releases/latest");
			using JsonDocument doc = JsonDocument.Parse(json);
			var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
			Version latestVersion = Version.Parse(tag.TrimStart('v'));
			var currentVersion = typeof(InteractiveForm).Assembly.GetName().Version!;
			if (latestVersion > currentVersion) {
				var versionString = latestVersion.ToString(3);
				ShowUpdateToast(versionString);
				AddUpdateMenuItem(versionString);
			}
		} catch { }
	}

	private void AddUpdateMenuItem(string version) {
		ToolStripMenuItem item = new($"{Resources.UpdateAvailable}: v{version}") {
			Font = new(notifyMenuStrip.Font, FontStyle.Bold)
		};
		item.Click += (s, e) => {
			try {
				Process.Start(new ProcessStartInfo(
					"https://github.com/nenning/DoubleClickFix/releases") { UseShellExecute = true });
			} catch { }
		};
		notifyMenuStrip.Items.Insert(0, item);
		notifyMenuStrip.Items.Insert(1, new ToolStripSeparator());

		updateLinkLabel.Text = Resources.UpdateAvailable;
		updateLinkLabel.Visible = true;
	}

	private static void ShowUpdateToast(string version) {
		try {
			const string releasesUrl = "https://github.com/nenning/DoubleClickFix/releases";
			var title = SecurityElement.Escape(Resources.UpdateAvailable);
			var body = SecurityElement.Escape(string.Format(Resources.UpdateAvailableMessage, version));
			var xml = $"""
                <toast activationType="protocol" launch="{releasesUrl}">
                    <visual><binding template="ToastGeneric">
                        <text>{title}</text>
                        <text>{body}</text>
                    </binding></visual>
                </toast>
                """;
			XmlDocument doc = new();
			doc.LoadXml(xml);
			ToastNotificationManager.CreateToastNotifier("DoubleClickFix").Show(new ToastNotification(doc));
		} catch { }
	}

}
