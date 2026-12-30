using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace kat_pcgw_nexus
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        [FlagsAttribute]
        public enum EXECUTION_STATE : uint
        {
            ES_AWAYMODE_REQUIRED = 0x00000040,
            ES_CONTINUOUS = 0x80000000,
            ES_DISPLAY_REQUIRED = 0x00000002,
            ES_SYSTEM_REQUIRED = 0x00000001
            // Legacy flag, should not be used.
            // ES_USER_PRESENT = 0x00000004
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern EXECUTION_STATE SetThreadExecutionState(EXECUTION_STATE esFlags);

        private void DisableSleepState()
        {
            SetThreadExecutionState(EXECUTION_STATE.ES_DISPLAY_REQUIRED | EXECUTION_STATE.ES_CONTINUOUS);
            OnMessageReceived("Sleep disabled while application is running.");
        }

        private const string NexusListsUrl = "https://gatewayservice.katvr.com/api/v1/nexus/lists";
        private const string QuestApkListsUrl = "https://gatewayservice.katvr.com/api/v1/nexus/apkLists";
        private const string GatewayMessagesUrl = "https://gatewayservice.katvr.com/api/v1/gateway/deviceMessages";

        private static readonly HttpClient SetupCheckHttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        private readonly DispatcherTimer _connectionRefreshTimer = new();
        private string? _nexusReleaseNotes;
        private string? _gatewayChangelog;
        private string? _gatewayInstalledVersion;
        private string? _questChangelog;
        private string? _questLatestVersion;
        private string? _questReleasedTime;
        private string? _questMetadataError;

        private void PopulateIpAddressComboBox(string CurrentIp)
        {
            var ipAddresses = GetIpAddressList();
            IpAddressComboBox.ItemsSource = ipAddresses;
            foreach (var ipAddressInfo in ipAddresses)
            {
                if (ipAddressInfo.AddressStr == CurrentIp)
                {
                    IpAddressComboBox.SelectedItem = ipAddressInfo;
                    break;
                }
            }
        }

        private List<IPAddressInfo> GetIpAddressList()
        {
            var list = new List<IPAddressInfo>();
            foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (networkInterface.OperationalStatus == OperationalStatus.Up)
                {
                    foreach (var unicastAddress in networkInterface.GetIPProperties().UnicastAddresses)
                    {
                        if (unicastAddress.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            list.Add(new IPAddressInfo {
                                AddressStr = unicastAddress.Address.ToString(),
                                AddressObj = unicastAddress.Address,
                                AdapterName = networkInterface.Name,
                            });
                        }
                    }
                }
            }
            return list;
        }

        // Define a simple class to hold IP address information
        public class IPAddressInfo
        {
            public required string AddressStr { get; set; }
            public required IPAddress AddressObj { get; set; }
            public required string AdapterName { get; set; }
        }

        public MainWindow()
        {
            InitializeComponent();
            IpAddressComboBox.SelectionChanged += IpAddressComboBox_SelectionChanged;
            PopulateIpAddressComboBox(NexusService.DetectLocalIPAddress() ?? "127.0.0.1");
            Loaded += MainWindow_Loaded;
            DisableSleepState();
            NexusService.Instance.BroadcastMessageReceived += OnMessageReceived;

            _connectionRefreshTimer.Interval = TimeSpan.FromSeconds(1);
            _connectionRefreshTimer.Tick += ConnectionRefreshTimer_Tick;

            // Retrieve version information
            var assembly = Assembly.GetExecutingAssembly();
            var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString()
                ?? "Unknown version";
            this.Title = $"kat_pcgw_nexus - Version {version}";
        }

        private void IpAddressComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.AddedItems.Count > 0)
            {
                var selectedAddress = (IPAddressInfo)e.AddedItems[0]!;
                NexusService.Instance.StopListening();
                NexusService.Instance.StartListening(selectedAddress.AddressObj);
            }
        }

        private void OnMessageReceived(string message)
        {
            Dispatcher.Invoke(() =>
            {
                ReceivedDataTextBox.AppendText(message + Environment.NewLine);
                ReceivedDataTextBox.ScrollToEnd();
            });
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            _connectionRefreshTimer.Stop();
            NexusService.Instance.BroadcastMessageReceived -= OnMessageReceived;
            NexusService.Instance.StopListening();
            base.OnClosing(e);
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            _connectionRefreshTimer.Start();
            try
            {
                await FetchAndDisplaySetupChecksAsync();
            }
            catch (Exception ex)
            {
                NexusVersionText.Text = "Error";
                NexusVersionText.ToolTip = ex.Message;
                SetStatus(NexusStatusText, "ERROR", Brushes.Firebrick);
                GatewayVersionText.Text = "Error";
                GatewayVersionText.ToolTip = ex.Message;
                SetStatus(GatewayStatusText, "ERROR", Brushes.Firebrick);
                QuestVersionText.Text = "Error";
                QuestVersionText.ToolTip = ex.Message;
                SetStatus(QuestStatusText, "ERROR", Brushes.Firebrick);
            }
        }

        private void ConnectionRefreshTimer_Tick(object? sender, EventArgs e)
        {
            UpdateQuestRow();
        }

        private async Task FetchAndDisplaySetupChecksAsync()
        {
            await Task.WhenAll(
                FetchNexusAsync(),
                FetchGatewayAsync(),
                FetchQuestAsync());
        }

        private async Task FetchNexusAsync()
        {
            try
            {
                string json = await SetupCheckHttpClient.GetStringAsync(NexusListsUrl);
                using var parsedJson = JsonDocument.Parse(json);
                var release = parsedJson.RootElement.GetProperty("data")[0];
                var version = GetString(release, "nexusVersion");
                if (string.IsNullOrWhiteSpace(version))
                {
                    throw new InvalidDataException("The Nexus response did not contain a version.");
                }

                var releasedTime = GetString(release, "releasedTime");
                var releaseContent = GetString(release, "releaseContent");
                if (string.IsNullOrWhiteSpace(releaseContent))
                {
                    releaseContent = GetString(release, "description");
                }

                _nexusReleaseNotes = $"Nexus {version}\n{releasedTime}\n\n{releaseContent}";
                NexusVersionText.Text = $"{version}{(string.IsNullOrWhiteSpace(releasedTime) ? "" : " @ " + releasedTime)}";
                NexusVersionText.ToolTip = null;
                ApplyNexusStatus(version);
            }
            catch (Exception ex)
            {
                _nexusReleaseNotes = $"Unable to fetch Nexus release notes: {ex.Message}";
                NexusVersionText.Text = "Unavailable";
                NexusVersionText.ToolTip = ex.Message;
                SetStatus(NexusStatusText, "ERROR", Brushes.Firebrick);
            }
        }

        private async Task FetchGatewayAsync()
        {
            var installedVersionTask = Task.Run(GetInstalledGatewayVersion);
            var changelogTask = FetchGatewayChangelogAsync();
            await Task.WhenAll(installedVersionTask, changelogTask);
            _gatewayInstalledVersion = installedVersionTask.Result;
            UpdateGatewayRow();
        }

        private async Task FetchGatewayChangelogAsync()
        {
            try
            {
                string json = await SetupCheckHttpClient.GetStringAsync(GatewayMessagesUrl);
                using var parsedJson = JsonDocument.Parse(json);
                var messages = parsedJson.RootElement.GetProperty("data");
                if (messages.ValueKind != JsonValueKind.Array)
                {
                    throw new InvalidDataException("The Gateway response did not contain messages.");
                }

                JsonElement? latest = null;
                string latestTime = "";
                foreach (var message in messages.EnumerateArray())
                {
                    var created = GetString(message, "createTime") ?? "";
                    if (latest == null || string.CompareOrdinal(created, latestTime) > 0)
                    {
                        latest = message.Clone();
                        latestTime = created;
                    }
                }

                if (latest == null)
                {
                    throw new InvalidDataException("No Gateway changelog entries were returned.");
                }

                var title = GetString(latest.Value, "messageTitle") ?? "Gateway update";
                var subtitle = GetString(latest.Value, "messageSubtitle") ?? "";
                var url = GetString(latest.Value, "messageUrl") ?? "";
                var contentZip = GetString(latest.Value, "messageContentZIP") ?? "";
                _gatewayChangelog = $"{title}\n{subtitle}\n{latestTime}\n{url}\n{contentZip}";
            }
            catch (Exception ex)
            {
                _gatewayChangelog = $"Unable to fetch the latest Gateway changelog: {ex.Message}";
            }
        }

        private void UpdateGatewayRow()
        {
            if (string.IsNullOrWhiteSpace(_gatewayInstalledVersion))
            {
                GatewayVersionText.Text = "Not detected";
                GatewayVersionText.ToolTip = "KAT Gateway.exe was not found in the standard installation directories.";
                SetStatus(GatewayStatusText, "UNKNOWN", Brushes.Gray);
                return;
            }

            GatewayVersionText.Text = _gatewayInstalledVersion;
            GatewayVersionText.ToolTip = null;
            ApplyGatewayStatus(_gatewayInstalledVersion);
        }

        private async Task FetchQuestAsync()
        {
            await FetchQuestLatestAsync();
            UpdateQuestRow();
        }

        private async Task FetchQuestLatestAsync()
        {
            try
            {
                string json = await SetupCheckHttpClient.GetStringAsync(QuestApkListsUrl);
                using var parsedJson = JsonDocument.Parse(json);
                var release = parsedJson.RootElement.GetProperty("data");
                var version = GetString(release, "softwareVertion");
                if (string.IsNullOrWhiteSpace(version))
                {
                    throw new InvalidDataException("The Quest response did not contain an APK version.");
                }

                _questLatestVersion = version;
                var releasedTime = GetString(release, "releasedTime");
                _questReleasedTime = releasedTime;
                var description = GetString(release, "description") ?? "";
                var downloadUrl = GetString(release, "downloadUrl") ?? "";
                _questChangelog = $"Gateway For Quest {version}\n{releasedTime}\n\n{description}\n{downloadUrl}";
                _questMetadataError = null;
            }
            catch (Exception ex)
            {
                _questLatestVersion = null;
                _questReleasedTime = null;
                _questMetadataError = ex.Message;
                _questChangelog = $"Unable to fetch the latest Quest changelog: {ex.Message}";
            }
        }

        private void UpdateQuestRow()
        {
            if (NexusService.Instance.HasActiveClient && NexusService.Instance.IsClientObsolete)
            {
                QuestVersionText.Text = _questLatestVersion == null
                    ? "Please update Quest Gateway"
                    : $"Please update → {_questLatestVersion}";
                QuestVersionText.ToolTip = "The connected Quest client used the legacy SyncConfig protocol.";
                SetStatus(QuestStatusText, "ERROR", Brushes.Firebrick);
                return;
            }

            if (!string.IsNullOrWhiteSpace(_questLatestVersion))
            {
                QuestVersionText.Text = $"{_questLatestVersion}{(string.IsNullOrWhiteSpace(_questReleasedTime) ? "" : " @ " + _questReleasedTime)}";
                QuestVersionText.ToolTip = null;
                ApplyQuestStatus(_questLatestVersion);
                return;
            }

            QuestVersionText.Text = "Unavailable";
            QuestVersionText.ToolTip = _questMetadataError ?? "Unable to fetch the latest Quest version.";
            SetStatus(QuestStatusText, "ERROR", Brushes.Firebrick);
        }

        private void NexusInfoButton_Click(object sender, RoutedEventArgs e)
        {
            ShowInfo(_nexusReleaseNotes, "Nexus release notes");
        }

        private void GatewayInfoButton_Click(object sender, RoutedEventArgs e)
        {
            ShowInfo(_gatewayChangelog, "Latest Gateway changelog");
        }

        private void QuestInfoButton_Click(object sender, RoutedEventArgs e)
        {
            ShowInfo(_questChangelog, "Latest Quest changelog");
        }

        private void ShowInfo(string? content, string title)
        {
            MessageBox.Show(
                this,
                string.IsNullOrWhiteSpace(content) ? "No release notes are available yet." : content,
                title,
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private static string? GetString(JsonElement element, string propertyName)
        {
            return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }

        private static void SetStatus(TextBlock control, string text, Brush color)
        {
            control.Text = text;
            control.Foreground = color;
        }

        private void ApplyNexusStatus(string version)
        {
            if (version == "2.1.8")
            {
                SetStatus(NexusStatusText, "OK", Brushes.ForestGreen);
            }
            else if (TryParseVersion(version, out var parsed) && parsed.Major == 2 && parsed.Minor == 1)
            {
                SetStatus(NexusStatusText, "WARN", Brushes.DarkOrange);
            }
            else
            {
                SetStatus(NexusStatusText, "ERROR", Brushes.Firebrick);
            }
        }

        private void ApplyGatewayStatus(string version)
        {
            if (!TryParseVersion(version, out var parsed))
            {
                SetStatus(GatewayStatusText, "ERROR", Brushes.Firebrick);
                return;
            }

            if (parsed == new Version(2, 4, 3) || parsed == new Version(3, 0, 2))
            {
                SetStatus(GatewayStatusText, "OK", Brushes.ForestGreen);
            }
            else if (parsed < new Version(2, 4, 3))
            {
                SetStatus(GatewayStatusText, "ERROR", Brushes.Firebrick);
            }
            else
            {
                SetStatus(GatewayStatusText, "WARN", Brushes.DarkOrange);
            }
        }

        private void ApplyQuestStatus(string version)
        {
            if (!TryParseVersion(version, out var parsed))
            {
                SetStatus(QuestStatusText, "ERROR", Brushes.Firebrick);
                return;
            }

            if (parsed == new Version(2, 2, 9))
            {
                SetStatus(QuestStatusText, "OK", Brushes.ForestGreen);
            }
            else if (parsed > new Version(2, 2, 9))
            {
                SetStatus(QuestStatusText, "WARN", Brushes.DarkOrange);
            }
            else
            {
                SetStatus(QuestStatusText, "ERROR", Brushes.Firebrick);
            }
        }

        private static bool TryParseVersion(string? value, out Version version)
        {
            version = null!;
            var match = Regex.Match(value ?? "", @"^\s*v?(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                return false;
            }

            var major = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var minor = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            var build = match.Groups[3].Success
                ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture)
                : 0;
            version = new Version(major, minor, build);
            return true;
        }

        private static string FormatVersion(Version version)
        {
            return $"{version.Major}.{version.Minor}.{version.Build}";
        }

        private static string? GetInstalledGatewayVersion()
        {
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                AppDomain.CurrentDomain.BaseDirectory
            };
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }
                paths.Add(Path.Combine(root, "KAT Gateway", "KAT Gateway.exe"));
                paths.Add(Path.Combine(root, "KAT Gateway.exe"));
            }
            paths.Add(@"C:\Program Files (x86)\KAT Gateway\KAT Gateway.exe");
            paths.Add(@"C:\Program Files\KAT Gateway\KAT Gateway.exe");

            foreach (var path in paths)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }
                    var fileVersion = FileVersionInfo.GetVersionInfo(path).FileVersion;
                    if (TryParseVersion(fileVersion, out var version))
                    {
                        return FormatVersion(version);
                    }
                }
                catch
                {
                    // Try the next installation location or the loaded Gateway library.
                }
            }

            try
            {
                var systemInfo = typeof(IBizLibrary.KATSDKInterfaceHelper).Assembly.GetType("IBizLibrary.System_Info");
                if (systemInfo != null)
                {
                    var major = GetIntField(systemInfo, "Version_Major");
                    var minor = GetIntField(systemInfo, "Version_Minor");
                    var revision = GetIntField(systemInfo, "Version_Revision");
                    if (major != null && minor != null && revision != null)
                    {
                        return $"{major}.{minor}.{revision}";
                    }
                }
            }
            catch
            {
                // Version detection is best-effort; the UI will report Not detected.
            }
            return null;
        }

        private static int? GetIntField(Type type, string fieldName)
        {
            return type.GetField(fieldName)?.GetValue(null) is int value ? value : null;
        }

    }
}
