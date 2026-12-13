using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using vibrance.GUI.AMD.vendor;
using vibrance.GUI.common;
using vibrance.GUI.NVIDIA;

namespace vibrance.GUI.AMD
{
    public class AmdDynamicVibranceProxy : IVibranceProxy
    {
        private readonly IAmdAdapter _amdAdapter;
        private List<ApplicationSetting> _applicationSettings;
        private readonly Dictionary<string, Tuple<ResolutionModeWrapper, List<ResolutionModeWrapper>>> _windowsResolutionSettings;
        private VibranceInfo _vibranceInfo;
        private WinEventHook _hook;
        private static Screen _gameScreen;
        private string _resolutionChangedDeviceName;
        private IntPtr _gameWindowHandle;
        private System.Threading.Timer _resolutionDebounceTimer;
        private readonly object _resolutionLock = new object();
        private const int ResolutionSwitchDelayMs = 150;

        public AmdDynamicVibranceProxy(IAmdAdapter amdAdapter, List<ApplicationSetting> applicationSettings, Dictionary<string, Tuple<ResolutionModeWrapper, List<ResolutionModeWrapper>>> windowsResolutionSettings)
        {
            _amdAdapter = amdAdapter;
            _applicationSettings = applicationSettings;
            _windowsResolutionSettings = windowsResolutionSettings;

            try
            {
                _vibranceInfo = new VibranceInfo();
                if (amdAdapter.IsAvailable())
                {
                    _vibranceInfo.isInitialized = true;
                    amdAdapter.Init();
                }

                if (_vibranceInfo.isInitialized)
                {
                    _hook = WinEventHook.GetInstance();
                    _hook.WinEventHookHandler += OnWinEventHook;
                }

            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.ToString());
                DialogResult result = MessageBox.Show(NvidiaDynamicVibranceProxy.NvapiErrorInitFailed, "vibranceGUI Error",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
                if (result == DialogResult.OK)
                {
                    Process.Start(NvidiaDynamicVibranceProxy.GuideLink);
                }
            }
        }

        public void SetApplicationSettings(List<ApplicationSetting> refApplicationSettings)
        {
            _applicationSettings = refApplicationSettings;
        }

        public void SetShouldRun(bool shouldRun)
        {
            _vibranceInfo.shouldRun = shouldRun;
        }

        public void SetNeverSwitchResolution(bool neverChangeResolution)
        {
            _vibranceInfo.neverChangeResolution = neverChangeResolution;
        }

        public void SetVibranceWindowsLevel(int vibranceWindowsLevel)
        {
            _vibranceInfo.userVibranceSettingDefault = vibranceWindowsLevel;
        }

        public void SetVibranceIngameLevel(int vibranceIngameLevel)
        {
            _vibranceInfo.userVibranceSettingActive = vibranceIngameLevel;
        }

        public bool UnloadLibraryEx()
        {
            _hook.RemoveWinEventHook();
            return true;
        }

        public void HandleDvcExit()
        {
            lock (_resolutionLock)
            {
                if (_resolutionDebounceTimer != null)
                {
                    _resolutionDebounceTimer.Dispose();
                    _resolutionDebounceTimer = null;
                }

                if (_resolutionChangedDeviceName != null)
                {
                    ResolutionHelper.RestoreDefaultResolution(_resolutionChangedDeviceName);
                    _resolutionChangedDeviceName = null;
                }
            }

            _amdAdapter.SetSaturationOnAllDisplays(_vibranceInfo.userVibranceSettingDefault);
        }

        public void SetAffectPrimaryMonitorOnly(bool affectPrimaryMonitorOnly)
        {
            _vibranceInfo.affectPrimaryMonitorOnly = affectPrimaryMonitorOnly;
        }

        public VibranceInfo GetVibranceInfo()
        {
            return _vibranceInfo;
        }

        public GraphicsAdapter GraphicsAdapter
        {
            get { return GraphicsAdapter.Amd; }
        }

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hWnd);

        private void OnWinEventHook(object sender, WinEventHookEventArgs e)
        {
            if (_applicationSettings.Count > 0)
            {
                ApplicationSetting applicationSetting = _applicationSettings.FirstOrDefault(x => string.Equals(x.Name, e.ProcessName, StringComparison.OrdinalIgnoreCase));
                if (applicationSetting != null)
                {
                    Screen screen = Screen.FromHandle(e.Handle);
                    _gameScreen = screen;
                    _gameWindowHandle = e.Handle;

                    if (_vibranceInfo.neverChangeResolution == false &&
                        applicationSetting.IsResolutionChangeNeeded &&
                        applicationSetting.ResolutionSettings != null &&
                        _windowsResolutionSettings.ContainsKey(screen.DeviceName) &&
                        _windowsResolutionSettings[screen.DeviceName].Item2.Contains(applicationSetting.ResolutionSettings))
                    {
                        ScheduleGameResolutionChange(e.Handle, screen, applicationSetting.ResolutionSettings);
                    }

                    _amdAdapter.SetSaturationOnAllDisplays(_vibranceInfo.userVibranceSettingDefault);
                    if (_vibranceInfo.affectPrimaryMonitorOnly)
                    {
                        _amdAdapter.SetSaturationOnDisplay(applicationSetting.IngameLevel, screen.DeviceName);
                    }
                    else
                    {
                        _amdAdapter.SetSaturationOnAllDisplays(applicationSetting.IngameLevel);
                    }
                }
                else
                {
                    IntPtr processHandle = e.Handle;
                    if (GetForegroundWindow() != processHandle)
                        return;

                    Screen screen = Screen.FromHandle(processHandle);
                    if (_vibranceInfo.neverChangeResolution == false &&
                        _resolutionChangedDeviceName != null &&
                        (string.Equals(_resolutionChangedDeviceName, screen.DeviceName, StringComparison.OrdinalIgnoreCase) ||
                         (_gameWindowHandle != IntPtr.Zero && IsIconic(_gameWindowHandle))))
                    {
                        ScheduleRestoreResolution(_resolutionChangedDeviceName);
                    }

                    _amdAdapter.SetSaturationOnAllDisplays(_vibranceInfo.userVibranceSettingDefault);
                }
            }
        }

        private void ScheduleGameResolutionChange(IntPtr expectedHwnd, Screen screen, ResolutionModeWrapper resolutionSettings)
        {
            lock (_resolutionLock)
            {
                if (_resolutionDebounceTimer != null)
                {
                    _resolutionDebounceTimer.Dispose();
                    _resolutionDebounceTimer = null;
                }

                _resolutionDebounceTimer = new System.Threading.Timer(_ =>
                {
                    lock (_resolutionLock)
                    {
                        if (_vibranceInfo.neverChangeResolution || GetForegroundWindow() != expectedHwnd || IsIconic(expectedHwnd))
                        {
                            return;
                        }

                        if (IsResolutionChangeNeeded(screen, resolutionSettings))
                        {
                            if (ResolutionHelper.ChangeResolutionEx(resolutionSettings, screen.DeviceName))
                            {
                                _resolutionChangedDeviceName = screen.DeviceName;
                            }
                        }
                        else
                        {
                            _resolutionChangedDeviceName = screen.DeviceName;
                        }
                    }
                }, null, ResolutionSwitchDelayMs, Timeout.Infinite);
            }
        }

        private void ScheduleRestoreResolution(string deviceName)
        {
            lock (_resolutionLock)
            {
                if (_resolutionDebounceTimer != null)
                {
                    _resolutionDebounceTimer.Dispose();
                    _resolutionDebounceTimer = null;
                }

                _resolutionDebounceTimer = new System.Threading.Timer(_ =>
                {
                    lock (_resolutionLock)
                    {
                        if (_vibranceInfo.neverChangeResolution || _resolutionChangedDeviceName == null)
                        {
                            return;
                        }

                        IntPtr fg = GetForegroundWindow();
                        if (fg == _gameWindowHandle && !IsIconic(_gameWindowHandle))
                        {
                            return;
                        }

                        if (ResolutionHelper.RestoreDefaultResolution(deviceName))
                        {
                            _resolutionChangedDeviceName = null;
                        }
                    }
                }, null, ResolutionSwitchDelayMs, Timeout.Infinite);
            }
        }

        private static bool IsResolutionChangeNeeded(Screen screen, ResolutionModeWrapper resolutionSettings)
        {
            Devmode mode;
            if (resolutionSettings != null && ResolutionHelper.GetCurrentResolutionSettings(out mode, screen.DeviceName) && !resolutionSettings.Equals(mode))
            {
                return true;
            }
            return false;
        }

        private static void PerformResolutionChange(Screen screen, ResolutionModeWrapper resolutionSettings)
        {
            ResolutionHelper.ChangeResolutionEx(resolutionSettings, screen.DeviceName);
        }
    }
}