using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SzMVC.Models;
using WpfBrush = global::System.Windows.Media.Brush;
using WpfColor = global::System.Windows.Media.Color;
using WpfKey = global::System.Windows.Input.Key;
using WpfKeyEventArgs = global::System.Windows.Input.KeyEventArgs;
using WpfMessageBox = global::System.Windows.MessageBox;
using WpfMessageBoxButton = global::System.Windows.MessageBoxButton;
using WpfMessageBoxImage = global::System.Windows.MessageBoxImage;
using WpfMouseButtonEventArgs = global::System.Windows.Input.MouseButtonEventArgs;
using WpfSolidColorBrush = global::System.Windows.Media.SolidColorBrush;

namespace SzMVC.Views
{
    /// <summary>
    /// A self-contained startup folder tree. Ordinary folders expand in place,
    /// while recording-day folders are terminal choices that launch the app.
    ///
    /// Network support: the "Network" root lists network locations the user has
    /// opened before, mapped network drives (including disconnected ones), and
    /// the computers File Explorer shows under Network. Expanding a computer
    /// lists its shared folders. Any network path can also be typed into the
    /// path box above the tree; it is remembered for the next launch.
    /// </summary>
    public partial class RecordingBrowserWindow : Window
    {
        private static readonly WpfBrush CompleteDotBrush = CreateFrozenBrush(34, 164, 71);
        private static readonly WpfBrush IncompleteDotBrush = CreateFrozenBrush(217, 54, 62);
        private static readonly WpfBrush NoSeizureDotBrush = CreateFrozenBrush(138, 152, 168);
        private static readonly WpfBrush CompleteTextBrush = CreateFrozenBrush(74, 222, 128);
        private static readonly WpfBrush IncompleteTextBrush = CreateFrozenBrush(248, 113, 113);
        private static readonly WpfBrush MutedTextBrush = CreateFrozenBrush(148, 163, 184);
        private static readonly WpfBrush TransparentBrush = CreateFrozenBrush(0, 0, 0, 0);

        /// <summary>
        /// How long a typed network path may take to answer before the user is
        /// told it is unreachable. An offline server can otherwise block for a
        /// minute or more inside Windows.
        /// </summary>
        private static readonly TimeSpan NetworkProbeTimeout = TimeSpan.FromSeconds(20);

        /// <summary>
        /// How long to wait for the Windows Network folder to list computers.
        /// Saved locations and mapped drives are still shown if this runs out.
        /// </summary>
        private static readonly TimeSpan NetworkDiscoveryTimeout = TimeSpan.FromSeconds(15);

        private CancellationTokenSource browserCancellation = new CancellationTokenSource();
        private int activeFolderLoads;
        private bool isNavigatingToTypedPath;

        public ObservableCollection<BrowserNode> RootNodes { get; } =
            new ObservableCollection<BrowserNode>();

        public string? SelectedAcqPath { get; private set; }

        public RecordingBrowserWindow()
        {
            InitializeComponent();
            DataContext = this;
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            await InitializeBrowserAsync();
        }

        private void Window_Closed(object? sender, EventArgs e)
        {
            browserCancellation.Cancel();
        }

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            await InitializeBrowserAsync();
        }

        private void Header_MouseLeftButtonDown(object sender, WpfMouseButtonEventArgs e)
        {
            if (e.ChangedButton != global::System.Windows.Input.MouseButton.Left)
                return;

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // The mouse may be released before dragging begins.
            }
        }

        private async Task InitializeBrowserAsync()
        {
            browserCancellation.Cancel();
            browserCancellation = new CancellationTokenSource();
            CancellationTokenSource currentBrowser = browserCancellation;

            RootNodes.Clear();
            OpenRecordingButton.IsEnabled = false;
            SelectionTextBlock.Text = "Select a recording date to continue.";
            LoadingOverlay.Visibility = Visibility.Visible;
            BusyTextBlock.Text = "Loading locations...";
            activeFolderLoads = 0;

            BrowserNode thisPcNode = BuildRootNodes();

            try
            {
                await LoadChildrenAsync(thisPcNode, currentBrowser);

                if (!currentBrowser.IsCancellationRequested &&
                    ReferenceEquals(browserCancellation, currentBrowser))
                {
                    thisPcNode.IsExpanded = true;
                }
            }
            finally
            {
                if (ReferenceEquals(browserCancellation, currentBrowser))
                {
                    LoadingOverlay.Visibility = Visibility.Collapsed;
                    UpdateBusyText();
                }
            }
        }

        private BrowserNode BuildRootNodes()
        {
            HashSet<string> addedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            AddKnownFolder(
                "Desktop",
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "🖥",
                addedPaths);

            AddOneDriveFolders(addedPaths);

            AddKnownFolder(
                "Documents",
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "📄",
                addedPaths);

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            AddKnownFolder(
                "Downloads",
                Path.Combine(userProfile, "Downloads"),
                "⬇",
                addedPaths);

            AddKnownFolder(
                "Music",
                Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                "♫",
                addedPaths);

            AddKnownFolder(
                "Pictures",
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "▣",
                addedPaths);

            AddKnownFolder(
                "Videos",
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                "▶",
                addedPaths);

            AddKnownFolder(
                string.IsNullOrWhiteSpace(Environment.UserName) ? "User Folder" : Environment.UserName,
                userProfile,
                "📁",
                addedPaths);

            BrowserNode thisPcNode = BrowserNode.CreateComputer("This PC");
            RootNodes.Add(thisPcNode);

            // Loaded only when expanded, because asking Windows for network
            // computers can take several seconds.
            RootNodes.Add(BrowserNode.CreateNetwork("Network"));

            return thisPcNode;
        }

        private void AddOneDriveFolders(HashSet<string> addedPaths)
        {
            string[] configuredPaths =
            {
                Environment.GetEnvironmentVariable("OneDriveCommercial") ?? string.Empty,
                Environment.GetEnvironmentVariable("OneDriveConsumer") ?? string.Empty,
                Environment.GetEnvironmentVariable("OneDrive") ?? string.Empty
            };

            foreach (string configuredPath in configuredPaths)
            {
                if (string.IsNullOrWhiteSpace(configuredPath) || !Directory.Exists(configuredPath))
                    continue;

                AddKnownFolder(
                    GetFolderName(configuredPath),
                    configuredPath,
                    "☁",
                    addedPaths);
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            if (string.IsNullOrWhiteSpace(userProfile) || !Directory.Exists(userProfile))
                return;

            try
            {
                foreach (string oneDrivePath in Directory
                    .EnumerateDirectories(userProfile, "OneDrive*", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    AddKnownFolder(
                        GetFolderName(oneDrivePath),
                        oneDrivePath,
                        "☁",
                        addedPaths);
                }
            }
            catch
            {
                // Configured OneDrive locations above remain available.
            }
        }

        private void AddKnownFolder(
            string displayName,
            string path,
            string iconText,
            HashSet<string> addedPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                return;

            string normalizedPath;

            try
            {
                normalizedPath = Path.GetFullPath(path);
            }
            catch
            {
                return;
            }

            if (!addedPaths.Add(normalizedPath))
                return;

            RootNodes.Add(BrowserNode.CreateFolder(
                displayName,
                normalizedPath,
                iconText));
        }

        private async void FolderTreeItem_Expanded(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is not TreeViewItem expandedItem ||
                expandedItem.DataContext is not BrowserNode node)
            {
                return;
            }

            e.Handled = true;
            await LoadChildrenAsync(node, browserCancellation);
        }

        private async Task LoadChildrenAsync(
            BrowserNode node,
            CancellationTokenSource currentBrowser)
        {
            if (node.ChildrenLoaded || node.IsLoading || node.IsRecordingDay || node.IsMessage)
                return;

            node.IsLoading = true;
            node.Children.Clear();
            node.Children.Add(BrowserNode.CreateMessage(
                node.IsNetwork ? "Looking for network locations..." : "Loading..."));
            BeginFolderLoad(currentBrowser);

            try
            {
                IReadOnlyList<BrowserNode> children = await Task.Run(
                    () => node.Kind switch
                    {
                        BrowserNodeKind.Computer => BuildDriveNodes(currentBrowser.Token),
                        BrowserNodeKind.Network => BuildNetworkNodes(currentBrowser.Token),
                        BrowserNodeKind.Server => BuildShareNodes(node.FullPath, currentBrowser.Token),
                        _ => BuildDirectoryNodes(node.FullPath, currentBrowser.Token)
                    },
                    currentBrowser.Token);

                if (currentBrowser.IsCancellationRequested ||
                    !ReferenceEquals(browserCancellation, currentBrowser))
                {
                    return;
                }

                node.Children.Clear();

                foreach (BrowserNode child in children)
                    node.Children.Add(child);

                node.ChildrenLoaded = true;
            }
            catch (OperationCanceledException)
            {
                // The browser was refreshed or closed.
            }
            catch (Exception ex)
            {
                if (!currentBrowser.IsCancellationRequested &&
                    ReferenceEquals(browserCancellation, currentBrowser))
                {
                    node.Children.Clear();
                    node.Children.Add(BrowserNode.CreateMessage(
                        $"Unable to open this location: {ex.Message}"));
                    node.ChildrenLoaded = true;
                }
            }
            finally
            {
                node.IsLoading = false;
                EndFolderLoad(currentBrowser);
            }
        }

        private static IReadOnlyList<BrowserNode> BuildDriveNodes(
            CancellationToken cancellationToken)
        {
            List<BrowserNode> results = new List<BrowserNode>();

            foreach (DriveInfo drive in DriveInfo
                .GetDrives()
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (!drive.IsReady)
                        continue;

                    string driveLetter = drive.Name.TrimEnd(
                        Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar);
                    string displayName = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                        ? driveLetter
                        : $"{drive.VolumeLabel} ({driveLetter})";

                    results.Add(BrowserNode.CreateDrive(displayName, drive.RootDirectory.FullName));
                }
                catch
                {
                    // A disconnected or inaccessible drive is skipped.
                }
            }

            return results;
        }

        private static IReadOnlyList<BrowserNode> BuildDirectoryNodes(
            string parentPath,
            CancellationToken cancellationToken)
        {
            List<BrowserNode> results = new List<BrowserNode>();

            DirectoryInfo[] directories = new DirectoryInfo(parentPath)
                .EnumerateDirectories("*", SearchOption.TopDirectoryOnly)
                .Where(IsVisibleFolder)
                .OrderBy(directory => directory.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (DirectoryInfo directory in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (LooksLikeRecordingDay(directory.Name))
                    results.Add(InspectRecordingDay(directory.FullName, directory.Name));
                else
                    results.Add(BrowserNode.CreateFolder(directory.Name, directory.FullName, "📁"));
            }

            return results;
        }

        // ─────────────────────────────────────────────────────────────────────
        // NETWORK
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Children of the Network root, in this order:
        ///   1. Locations the user opened through the path box (most recent first).
        ///   2. Mapped network drives, including remembered drives that are
        ///      currently disconnected (Windows reconnects them on first access).
        ///   3. Computers: every server behind items 1 and 2, plus the computers
        ///      File Explorer lists under Network. Expanding one lists its shares.
        /// Nothing here touches the network except the computer discovery, so an
        /// offline server cannot stop the list from appearing.
        /// </summary>
        private static IReadOnlyList<BrowserNode> BuildNetworkNodes(
            CancellationToken cancellationToken)
        {
            List<BrowserNode> results = new List<BrowserNode>();
            HashSet<string> addedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> servers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string location in NetworkLocationStore.Load())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!addedPaths.Add(TrimTrailingSeparators(location)))
                    continue;

                results.Add(CreateSavedLocationNode(location));

                string? server = GetUncServer(location);
                if (server != null)
                    servers.Add(server);
            }

            DriveInfo[] drives;

            try
            {
                drives = DriveInfo.GetDrives();
            }
            catch
            {
                drives = Array.Empty<DriveInfo>();
            }

            foreach (DriveInfo drive in drives.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (drive.DriveType != DriveType.Network)
                        continue;

                    string rootPath = drive.RootDirectory.FullName;
                    if (!addedPaths.Add(TrimTrailingSeparators(rootPath)))
                        continue;

                    string driveLetter = drive.Name.TrimEnd(
                        Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar);

                    // Deliberately not reading IsReady or VolumeLabel: both wait
                    // on the server and a disconnected drive can stall for a long
                    // time. The UNC path comes from the local mapping instead.
                    string? uncPath = TryGetMappedDriveUncPath(driveLetter);
                    string displayName = string.IsNullOrWhiteSpace(uncPath)
                        ? driveLetter
                        : $"{driveLetter}  {uncPath}";

                    results.Add(BrowserNode.CreateDrive(displayName, rootPath));

                    string? server = GetUncServer(uncPath);
                    if (server != null)
                        servers.Add(server);
                }
                catch
                {
                    // An unusual drive entry is skipped.
                }
            }

            foreach (string computer in DiscoverNetworkComputers(cancellationToken))
                servers.Add(computer);

            foreach (string server in servers.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (addedPaths.Add(server))
                    results.Add(BrowserNode.CreateServer(server));
            }

            if (results.Count == 0)
            {
                results.Add(BrowserNode.CreateMessage(
                    "No network locations found. Type a network path above, " +
                    @"for example \\server\share, then press Go."));
            }

            return results;
        }

        private static IReadOnlyList<BrowserNode> BuildShareNodes(
            string server,
            CancellationToken cancellationToken)
        {
            List<BrowserNode> results = new List<BrowserNode>();

            foreach (string share in GetDiskShares(server))
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(BrowserNode.CreateFolder(share, $@"{server}\{share}", "📂"));
            }

            if (results.Count == 0)
            {
                results.Add(BrowserNode.CreateMessage(
                    "No shared folders are visible on this computer."));
            }

            return results;
        }

        private static BrowserNode CreateSavedLocationNode(string path)
        {
            return IsServerOnlyPath(path)
                ? BrowserNode.CreateServer(path)
                : BrowserNode.CreateFolder(path, path, "📌");
        }

        /// <summary>
        /// Returns the computers File Explorer shows under Network, as \\NAME
        /// paths. This uses the same Shell folder Explorer uses, so it finds what
        /// Explorer finds and nothing when network discovery is turned off. The
        /// Shell objects need an STA thread, and discovery is abandoned after
        /// <see cref="NetworkDiscoveryTimeout"/> so a slow network cannot hold up
        /// the rest of the Network list.
        /// </summary>
        private static IReadOnlyList<string> DiscoverNetworkComputers(
            CancellationToken cancellationToken)
        {
            const int NetworkFolderId = 18; // ShellSpecialFolderConstants.ssfNETWORK

            List<string> computers = new List<string>();

            Thread worker = new Thread(() =>
            {
                object? shellObject = null;

                try
                {
                    Type? shellType = Type.GetTypeFromProgID("Shell.Application");
                    if (shellType == null)
                        return;

                    shellObject = Activator.CreateInstance(shellType);
                    if (shellObject == null)
                        return;

                    dynamic shell = shellObject;
                    dynamic? networkFolder = shell.NameSpace(NetworkFolderId);
                    if (networkFolder == null)
                        return;

                    dynamic items = networkFolder.Items();
                    int count = items.Count;

                    for (int index = 0; index < count; index++)
                    {
                        try
                        {
                            dynamic item = items.Item(index);
                            object? rawPath = item.Path;
                            string itemPath = rawPath as string ?? string.Empty;

                            // Computers are \\NAME. Printers, media servers and
                            // other devices use Shell IDs and are skipped.
                            if (IsServerOnlyPath(itemPath))
                            {
                                lock (computers)
                                    computers.Add(itemPath);
                            }
                        }
                        catch
                        {
                            // One unreadable item must not hide the others.
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Network computer discovery failed: {ex.Message}");
                }
                finally
                {
                    if (shellObject != null && Marshal.IsComObject(shellObject))
                        Marshal.FinalReleaseComObject(shellObject);
                }
            })
            {
                IsBackground = true,
                Name = "Network discovery"
            };

            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();

            Stopwatch elapsed = Stopwatch.StartNew();

            while (!worker.Join(100))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (elapsed.Elapsed > NetworkDiscoveryTimeout)
                    break;
            }

            lock (computers)
                return computers.ToArray();
        }

        // Filled in by the marshaller, never assigned in C#.
#pragma warning disable CS0649
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShareInfo1
        {
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? NetName;

            public uint Type;

            [MarshalAs(UnmanagedType.LPWStr)]
            public string? Remark;
        }
#pragma warning restore CS0649

        [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetShareEnum(
            string serverName,
            int level,
            out IntPtr buffer,
            int preferredMaximumLength,
            out int entriesRead,
            out int totalEntries,
            ref int resumeHandle);

        [DllImport("Netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr buffer);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetGetConnection(
            string localName,
            StringBuilder remoteName,
            ref int length);

        /// <summary>
        /// Lists the ordinary shared folders on a server. Printer shares and
        /// hidden or administrative shares (C$, ADMIN$, IPC$) are left out.
        /// Throws when the server cannot be reached or refuses the request.
        /// </summary>
        private static List<string> GetDiskShares(string server)
        {
            const int MaxPreferredLength = -1;
            const int ErrorMoreData = 234;
            const uint ShareTypeMask = 0x000000FF;
            const uint ShareTypeDisk = 0x00000000;
            const uint ShareTypeSpecial = 0x80000000;

            List<string> shares = new List<string>();
            int resumeHandle = 0;
            int status;

            do
            {
                status = NetShareEnum(
                    server,
                    1,
                    out IntPtr buffer,
                    MaxPreferredLength,
                    out int entriesRead,
                    out _,
                    ref resumeHandle);

                if (status != 0 && status != ErrorMoreData)
                    throw new Win32Exception(status);

                try
                {
                    int entrySize = Marshal.SizeOf<ShareInfo1>();

                    for (int index = 0; index < entriesRead; index++)
                    {
                        ShareInfo1 info = Marshal.PtrToStructure<ShareInfo1>(
                            buffer + index * entrySize);

                        string name = info.NetName ?? string.Empty;

                        if (name.Length == 0 ||
                            name.EndsWith("$", StringComparison.Ordinal) ||
                            (info.Type & ShareTypeSpecial) != 0 ||
                            (info.Type & ShareTypeMask) != ShareTypeDisk)
                        {
                            continue;
                        }

                        shares.Add(name);
                    }
                }
                finally
                {
                    if (buffer != IntPtr.Zero)
                        NetApiBufferFree(buffer);
                }
            }
            while (status == ErrorMoreData);

            return shares
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Returns the \\server\share a drive letter is mapped to, or null. This
        /// reads the local mapping and works for disconnected drives as well.
        /// </summary>
        private static string? TryGetMappedDriveUncPath(string driveLetter)
        {
            const int ErrorConnectionUnavailable = 1201;

            try
            {
                int length = 1024;
                StringBuilder remoteName = new StringBuilder(length);
                int status = WNetGetConnection(driveLetter, remoteName, ref length);

                return (status == 0 || status == ErrorConnectionUnavailable) &&
                       remoteName.Length > 0
                    ? remoteName.ToString()
                    : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsUncPath(string? path)
            => !string.IsNullOrEmpty(path) &&
               path.StartsWith(@"\\", StringComparison.Ordinal) &&
               path.Length > 2;

        /// <summary>True for \\SERVER with no share part.</summary>
        private static bool IsServerOnlyPath(string? path)
            => IsUncPath(path) && path!.IndexOf('\\', 2) < 0;

        /// <summary>\\server\share\folder → \\server. Null for non-UNC paths.</summary>
        private static string? GetUncServer(string? path)
        {
            if (!IsUncPath(path))
                return null;

            int separator = path!.IndexOf('\\', 2);
            return separator < 0 ? path : path.Substring(0, separator);
        }

        private static string TrimTrailingSeparators(string path)
        {
            string trimmed = path.TrimEnd('\\', '/');

            // Keep drive roots such as Z:\ and the \\ of a UNC prefix intact.
            if (trimmed.Length == 2 && trimmed[1] == ':')
                return trimmed + "\\";

            return trimmed.Length == 0 ? path : trimmed;
        }

        private static bool PathsEqual(string? first, string? second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
                return false;

            return string.Equals(
                TrimTrailingSeparators(first),
                TrimTrailingSeparators(second),
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Cleans up a pasted or typed path: surrounding quotes and spaces,
        /// forward slashes, doubled separators, and a trailing separator.
        /// </summary>
        private static string NormalizeTypedPath(string? text)
        {
            string path = (text ?? string.Empty)
                .Trim()
                .Trim('"')
                .Trim()
                .Replace('/', '\\');

            if (path.Length == 0)
                return path;

            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                string[] parts = path
                    .Substring(2)
                    .Split('\\', StringSplitOptions.RemoveEmptyEntries);

                return parts.Length == 0
                    ? string.Empty
                    : @"\\" + string.Join("\\", parts);
            }

            return TrimTrailingSeparators(path);
        }

        private enum LocationProbeResult
        {
            Folder,
            Server,
            NotFound,
            TimedOut
        }

        /// <summary>
        /// Checks a typed path away from the UI thread, with a time limit.
        /// </summary>
        private static async Task<(LocationProbeResult Result, string Detail)> ProbeLocationAsync(
            string path)
        {
            Task<(LocationProbeResult, string)> probe = Task.Run(() =>
            {
                try
                {
                    if (IsServerOnlyPath(path))
                    {
                        GetDiskShares(path);
                        return (LocationProbeResult.Server, string.Empty);
                    }

                    return Directory.Exists(path)
                        ? (LocationProbeResult.Folder, string.Empty)
                        : (LocationProbeResult.NotFound, string.Empty);
                }
                catch (Exception ex)
                {
                    return (LocationProbeResult.NotFound, ex.Message);
                }
            });

            Task finished = await Task.WhenAny(probe, Task.Delay(NetworkProbeTimeout));

            return ReferenceEquals(finished, probe)
                ? await probe
                : (LocationProbeResult.TimedOut, string.Empty);
        }

        private async void GoToPathButton_Click(object sender, RoutedEventArgs e)
        {
            await GoToTypedPathAsync();
        }

        private async void PathTextBox_KeyDown(object sender, WpfKeyEventArgs e)
        {
            if (e.Key != WpfKey.Enter)
                return;

            e.Handled = true;
            await GoToTypedPathAsync();
        }

        /// <summary>
        /// Opens a typed folder under Network, remembers it for next time, and
        /// selects it. A recording-day path is saved as its parent folder so the
        /// day appears as an openable row, and that row is selected.
        /// </summary>
        private async Task GoToTypedPathAsync()
        {
            if (isNavigatingToTypedPath)
                return;

            string path = NormalizeTypedPath(PathTextBox.Text);

            if (path.Length == 0)
            {
                SelectionTextBlock.Text =
                    @"Type a network path such as \\server\share\Units, then press Go.";
                PathTextBox.Focus();
                return;
            }

            if (!Path.IsPathFullyQualified(path))
            {
                WpfMessageBox.Show(
                    this,
                    "Type a full path, for example:\n\n" +
                    @"\\server\share\Units" + "\n" +
                    @"Z:\Units",
                    "Network Path",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Information);
                return;
            }

            CancellationTokenSource currentBrowser = browserCancellation;
            isNavigatingToTypedPath = true;
            GoToPathButton.IsEnabled = false;
            PathTextBox.IsEnabled = false;
            BusyTextBlock.Text = $"Connecting to {path}...";

            try
            {
                (LocationProbeResult result, string detail) = await ProbeLocationAsync(path);

                if (!ReferenceEquals(browserCancellation, currentBrowser))
                    return;

                if (result == LocationProbeResult.TimedOut)
                {
                    WpfMessageBox.Show(
                        this,
                        $"The network location did not respond within " +
                        $"{NetworkProbeTimeout.TotalSeconds:0} seconds:\n\n{path}\n\n" +
                        "Check that you are connected to the network (or VPN) and try again.",
                        "Network Path Not Responding",
                        WpfMessageBoxButton.OK,
                        WpfMessageBoxImage.Warning);
                    return;
                }

                if (result == LocationProbeResult.NotFound)
                {
                    string reason = string.IsNullOrWhiteSpace(detail)
                        ? string.Empty
                        : $"{detail}\n\n";

                    WpfMessageBox.Show(
                        this,
                        $"This folder could not be found or you do not have access to it:\n\n{path}\n\n" +
                        reason +
                        "Check the spelling and your network connection. If the share asks " +
                        "for a password, open it once in File Explorer, then try again.",
                        "Network Path Not Found",
                        WpfMessageBoxButton.OK,
                        WpfMessageBoxImage.Warning);
                    return;
                }

                string savedPath = path;
                string? recordingDayPath = null;

                if (result == LocationProbeResult.Folder &&
                    LooksLikeRecordingDay(GetFolderName(path)))
                {
                    string? parent = Path.GetDirectoryName(path);

                    if (!string.IsNullOrWhiteSpace(parent))
                    {
                        savedPath = parent;
                        recordingDayPath = path;
                    }
                }

                NetworkLocationStore.Add(savedPath);

                BrowserNode? networkNode = RootNodes.FirstOrDefault(node => node.IsNetwork);
                if (networkNode == null)
                    return;

                // Let an in-progress Network load finish first, or it would
                // replace the node added below.
                while (networkNode.IsLoading &&
                       ReferenceEquals(browserCancellation, currentBrowser))
                {
                    await Task.Delay(100);
                }

                if (!ReferenceEquals(browserCancellation, currentBrowser))
                    return;

                BrowserNode? locationNode;

                if (networkNode.ChildrenLoaded)
                {
                    locationNode = networkNode.Children.FirstOrDefault(node =>
                        !node.IsMessage && PathsEqual(node.FullPath, savedPath));

                    if (locationNode != null)
                        networkNode.Children.Remove(locationNode);

                    foreach (BrowserNode message in networkNode.Children
                        .Where(node => node.IsMessage)
                        .ToArray())
                    {
                        networkNode.Children.Remove(message);
                    }

                    locationNode ??= CreateSavedLocationNode(savedPath);
                    networkNode.Children.Insert(0, locationNode);
                }
                else
                {
                    // The saved list is read during this load, so the new
                    // location is already included.
                    await LoadChildrenAsync(networkNode, currentBrowser);

                    if (!ReferenceEquals(browserCancellation, currentBrowser))
                        return;

                    locationNode = networkNode.Children.FirstOrDefault(node =>
                        !node.IsMessage && PathsEqual(node.FullPath, savedPath));

                    if (locationNode == null)
                    {
                        locationNode = CreateSavedLocationNode(savedPath);
                        networkNode.Children.Insert(0, locationNode);
                    }
                }

                networkNode.IsExpanded = true;

                // Load before expanding so the Expanded event does not start a
                // second load that this method cannot wait for.
                await LoadChildrenAsync(locationNode, currentBrowser);

                if (!ReferenceEquals(browserCancellation, currentBrowser))
                    return;

                locationNode.IsExpanded = true;

                BrowserNode? recordingDayNode = recordingDayPath == null
                    ? null
                    : locationNode.Children.FirstOrDefault(node =>
                        PathsEqual(node.FullPath, recordingDayPath));

                (recordingDayNode ?? locationNode).IsSelected = true;
                PathTextBox.Clear();
                FolderTreeView.Focus();
            }
            finally
            {
                isNavigatingToTypedPath = false;
                GoToPathButton.IsEnabled = true;
                PathTextBox.IsEnabled = true;
                UpdateBusyText();
            }
        }

        /// <summary>
        /// Network locations opened through the path box, kept per Windows user
        /// in %LOCALAPPDATA%\SzMVC\NetworkLocations.txt, most recent first.
        /// </summary>
        private static class NetworkLocationStore
        {
            private const int MaxLocations = 20;

            private static string StorePath => Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SzMVC",
                "NetworkLocations.txt");

            public static List<string> Load()
            {
                try
                {
                    string storePath = StorePath;

                    if (!File.Exists(storePath))
                        return new List<string>();

                    return File.ReadAllLines(storePath)
                        .Select(line => line.Trim())
                        .Where(line => line.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(MaxLocations)
                        .ToList();
                }
                catch
                {
                    // A missing or unreadable list only hides saved shortcuts.
                    return new List<string>();
                }
            }

            public static void Add(string path)
            {
                try
                {
                    List<string> locations = Load();
                    locations.RemoveAll(existing => PathsEqual(existing, path));
                    locations.Insert(0, path);

                    string storePath = StorePath;
                    string? folder = Path.GetDirectoryName(storePath);

                    if (!string.IsNullOrWhiteSpace(folder))
                        Directory.CreateDirectory(folder);

                    File.WriteAllLines(storePath, locations.Take(MaxLocations));
                }
                catch (Exception ex)
                {
                    // The location still opens for this session.
                    Debug.WriteLine($"Could not save the network location list: {ex.Message}");
                }
            }
        }

        // ─────────────────────────────────────────────────────────────────────

        private static bool IsVisibleFolder(DirectoryInfo directory)
        {
            try
            {
                FileAttributes hiddenAttributes = FileAttributes.Hidden | FileAttributes.System;
                return (directory.Attributes & hiddenAttributes) == 0;
            }
            catch
            {
                return false;
            }
        }

        private static BrowserNode InspectRecordingDay(string folder, string folderName)
        {
            string? acqPath;

            try
            {
                acqPath = FindAcqForRecordingDay(folder, folderName);
            }
            catch (Exception ex)
            {
                // Only the recording-day folder itself being unreadable reaches
                // here. Subfolders that cannot be read are skipped by the search.
                return BrowserNode.CreateRecordingDay(
                    folder,
                    folderName,
                    acqPath: null,
                    statusText: "Unable to inspect",
                    statusBrush: NoSeizureDotBrush,
                    statusTextBrush: MutedTextBrush,
                    toolTipText: $"{folder}\n{ex.Message}");
            }

            if (string.IsNullOrWhiteSpace(acqPath))
            {
                return BrowserNode.CreateRecordingDay(
                    folder,
                    folderName,
                    acqPath: null,
                    statusText: "No seizure file",
                    statusBrush: NoSeizureDotBrush,
                    statusTextBrush: MutedTextBrush,
                    toolTipText: $"{folder}\nNo unique ACQ file was found.");
            }

            try
            {
                string baseFileName = GetBaseAcqName(acqPath);
                string acqFolder = Path.GetDirectoryName(acqPath) ?? folder;
                string seizureFolder = Path.Combine(acqFolder, "Seizure");
                string currentSummaryPath = Path.Combine(seizureFolder, $"{baseFileName}.txt");

                if (!File.Exists(currentSummaryPath))
                {
                    return BrowserNode.CreateRecordingDay(
                        folder,
                        folderName,
                        acqPath,
                        "No seizure file",
                        NoSeizureDotBrush,
                        MutedTextBrush,
                        $"{folder}\nACQ: {Path.GetFileName(acqPath)}\nNo seizure summary file was found.");
                }

                ReviewSessionState reviewState = new ReviewSessionService(acqPath).Load(0);
                double completePercent = NormalizePercent(reviewState.CompletePercent);
                // Use the service's completion decision, just like File Review
                // Status. A separate browser cutoff previously left 99.9% red.
                bool isCompleted = reviewState.IsCompleted;

                // Do not round 98.999% up to 99%, or 99.999% up to 100%.
                // This affects the label only; the saved progress is unchanged.
                double displayPercent = Math.Floor(completePercent * 100.0) / 100.0;
                string percentText = displayPercent.ToString("0.##", CultureInfo.InvariantCulture);
                string reviewText = $"Seizure file • {percentText}% complete";

                return BrowserNode.CreateRecordingDay(
                    folder,
                    folderName,
                    acqPath,
                    reviewText,
                    isCompleted ? CompleteDotBrush : IncompleteDotBrush,
                    isCompleted ? CompleteTextBrush : IncompleteTextBrush,
                    $"{folder}\nACQ: {Path.GetFileName(acqPath)}\nSeizure file: {Path.GetFileName(currentSummaryPath)}\nReview: {percentText}%");
            }
            catch (Exception ex)
            {
                // The ACQ was found, so the recording can still be opened. Only its
                // review status (for example, a locked or unreadable settings file)
                // could not be read, which must not hide the recording.
                return BrowserNode.CreateRecordingDay(
                    folder,
                    folderName,
                    acqPath,
                    "Review status unavailable",
                    NoSeizureDotBrush,
                    MutedTextBrush,
                    $"{folder}\nACQ: {Path.GetFileName(acqPath)}\nReview status could not be read: {ex.Message}");
            }
        }

        /// <summary>
        /// Top-level search of a recording-day folder. Inaccessible entries are not
        /// ignored, so a folder the user cannot read still throws and shows
        /// "Unable to inspect" with the real reason instead of looking empty.
        /// AttributesToSkip = 0 keeps hidden and system files included, matching the
        /// previous SearchOption-based search (a new EnumerationOptions skips them
        /// by default).
        /// </summary>
        private static readonly EnumerationOptions TopLevelAcqSearchOptions = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0
        };

        /// <summary>
        /// Nested search, used only after the top level of the same folder was read
        /// successfully. Subfolders the user cannot read are skipped instead of
        /// failing the whole recording day.
        /// </summary>
        private static readonly EnumerationOptions NestedAcqSearchOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0
        };

        private static string? FindAcqForRecordingDay(string folder, string dayName)
        {
            string[] directCandidates = FindAcqCandidates(folder, TopLevelAcqSearchOptions);
            string? directMatch = ChooseAcqCandidate(directCandidates, dayName);

            if (!string.IsNullOrWhiteSpace(directMatch))
                return directMatch;

            if (directCandidates.Length == 0)
            {
                // An ACQ inside a subfolder that cannot be read is not seen here.
                // If exactly one readable ACQ remains, it is the one offered.
                string[] nestedCandidates = FindAcqCandidates(folder, NestedAcqSearchOptions);
                return ChooseAcqCandidate(nestedCandidates, dayName);
            }

            return null;
        }

        private static string[] FindAcqCandidates(string folder, EnumerationOptions options)
        {
            return Directory
                .EnumerateFiles(folder, "*", options)
                .Where(path => string.Equals(
                    Path.GetExtension(path),
                    ".acq",
                    StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        private static string? ChooseAcqCandidate(string[] candidates, string dayName)
        {
            if (candidates.Length == 0)
                return null;

            string[] preferredNames =
            {
                $"{dayName}-000.acq",
                $"{dayName}.acq"
            };

            foreach (string preferredName in preferredNames)
            {
                string? preferredPath = candidates.FirstOrDefault(path =>
                    string.Equals(
                        Path.GetFileName(path),
                        preferredName,
                        StringComparison.OrdinalIgnoreCase));

                if (!string.IsNullOrWhiteSpace(preferredPath))
                    return preferredPath;
            }

            return candidates.Length == 1 ? candidates[0] : null;
        }

        private static bool LooksLikeRecordingDay(string folderName)
        {
            return DateTime.TryParseExact(
                folderName,
                "yyyyMMdd-HHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _);
        }

        private static string GetBaseAcqName(string acqPath)
        {
            string name = Path.GetFileNameWithoutExtension(acqPath);

            if (name.EndsWith("-000", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);

            return name;
        }

        private static string GetFolderName(string folder)
        {
            string trimmed = folder.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? folder : name;
        }

        private static double NormalizePercent(double percent)
        {
            if (double.IsNaN(percent) || double.IsInfinity(percent))
                return 0.0;

            return Math.Max(0.0, Math.Min(100.0, percent));
        }

        private void FolderTreeView_SelectedItemChanged(
            object sender,
            RoutedPropertyChangedEventArgs<object> e)
        {
            BrowserNode? node = e.NewValue as BrowserNode;
            bool canOpen = node?.CanOpen == true;
            OpenRecordingButton.IsEnabled = canOpen;

            if (node?.IsRecordingDay != true)
            {
                SelectionTextBlock.Text =
                    "Expand drives, folders or Network, then select a recording date.";
                return;
            }

            if (canOpen)
            {
                SelectionTextBlock.Text =
                    $"{node.FullPath}\n{node.StatusText}";
            }
            else
            {
                SelectionTextBlock.Text =
                    $"{node.FullPath}\nThis recording date is unavailable.";
            }
        }

        private void FolderTreeView_MouseDoubleClick(
            object sender,
            WpfMouseButtonEventArgs e)
        {
            if (FolderTreeView.SelectedItem is BrowserNode node && node.CanOpen)
            {
                e.Handled = true;
                OpenRecording(node);
            }
        }

        private void FolderTreeView_PreviewKeyDown(object sender, WpfKeyEventArgs e)
        {
            if (e.Key == WpfKey.Enter &&
                FolderTreeView.SelectedItem is BrowserNode node &&
                node.CanOpen)
            {
                e.Handled = true;
                OpenRecording(node);
            }
        }

        private void OpenRecordingButton_Click(object sender, RoutedEventArgs e)
        {
            if (FolderTreeView.SelectedItem is BrowserNode node && node.CanOpen)
                OpenRecording(node);
        }

        private void OpenRecording(BrowserNode node)
        {
            if (string.IsNullOrWhiteSpace(node.AcqPath) || !File.Exists(node.AcqPath))
            {
                WpfMessageBox.Show(
                    this,
                    "The ACQ file is no longer available. Refresh the browser and try again.",
                    "ACQ File Not Found",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Warning);

                return;
            }

            SelectedAcqPath = node.AcqPath;
            DialogResult = true;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void BeginFolderLoad(CancellationTokenSource currentBrowser)
        {
            if (!ReferenceEquals(browserCancellation, currentBrowser))
                return;

            activeFolderLoads++;
            UpdateBusyText();
        }

        private void EndFolderLoad(CancellationTokenSource currentBrowser)
        {
            if (!ReferenceEquals(browserCancellation, currentBrowser))
                return;

            activeFolderLoads = Math.Max(0, activeFolderLoads - 1);
            UpdateBusyText();
        }

        private void UpdateBusyText()
        {
            if (isNavigatingToTypedPath)
                return;

            BusyTextBlock.Text = activeFolderLoads > 0
                ? "Checking folders..."
                : string.Empty;
        }

        private static WpfBrush CreateFrozenBrush(byte red, byte green, byte blue)
            => CreateFrozenBrush(255, red, green, blue);

        private static WpfBrush CreateFrozenBrush(byte alpha, byte red, byte green, byte blue)
        {
            WpfSolidColorBrush brush = new WpfSolidColorBrush(
                WpfColor.FromArgb(alpha, red, green, blue));
            brush.Freeze();
            return brush;
        }

        public sealed class BrowserNode : INotifyPropertyChanged
        {
            private bool isExpanded;
            private bool isSelected;

            internal BrowserNodeKind Kind { get; }
            internal bool ChildrenLoaded { get; set; }
            internal bool IsLoading { get; set; }

            public string DisplayName { get; }
            public string FullPath { get; }
            public string? AcqPath { get; }
            public string IconText { get; }
            public string StatusText { get; }
            public string ToolTipText { get; }
            public WpfBrush StatusBrush { get; }
            public WpfBrush StatusTextBrush { get; }
            public bool IsRecordingDay => Kind == BrowserNodeKind.RecordingDay;
            public bool IsComputer => Kind == BrowserNodeKind.Computer;
            public bool IsNetwork => Kind == BrowserNodeKind.Network;
            public bool IsServer => Kind == BrowserNodeKind.Server;
            public bool IsMessage => Kind == BrowserNodeKind.Message;
            public bool CanOpen => IsRecordingDay && !string.IsNullOrWhiteSpace(AcqPath);

            public ObservableCollection<BrowserNode> Children { get; } =
                new ObservableCollection<BrowserNode>();

            public bool IsExpanded
            {
                get => isExpanded;
                set => SetField(ref isExpanded, value);
            }

            public bool IsSelected
            {
                get => isSelected;
                set => SetField(ref isSelected, value);
            }

            public event PropertyChangedEventHandler? PropertyChanged;

            private BrowserNode(
                BrowserNodeKind kind,
                string displayName,
                string fullPath,
                string? acqPath,
                string iconText,
                string statusText,
                WpfBrush statusBrush,
                WpfBrush statusTextBrush,
                string toolTipText,
                bool childrenLoaded)
            {
                Kind = kind;
                DisplayName = displayName;
                FullPath = fullPath;
                AcqPath = acqPath;
                IconText = iconText;
                StatusText = statusText;
                StatusBrush = statusBrush;
                StatusTextBrush = statusTextBrush;
                ToolTipText = toolTipText;
                ChildrenLoaded = childrenLoaded;

                if (!childrenLoaded)
                    Children.Add(CreateMessage("Loading..."));
            }

            internal static BrowserNode CreateComputer(string displayName)
            {
                return new BrowserNode(
                    BrowserNodeKind.Computer,
                    displayName,
                    string.Empty,
                    null,
                    "💻",
                    string.Empty,
                    TransparentBrush,
                    MutedTextBrush,
                    displayName,
                    childrenLoaded: false);
            }

            internal static BrowserNode CreateNetwork(string displayName)
            {
                return new BrowserNode(
                    BrowserNodeKind.Network,
                    displayName,
                    string.Empty,
                    null,
                    "🌐",
                    string.Empty,
                    TransparentBrush,
                    MutedTextBrush,
                    "Network drives, shared folders and computers on the network",
                    childrenLoaded: false);
            }

            internal static BrowserNode CreateServer(string serverPath)
            {
                return new BrowserNode(
                    BrowserNodeKind.Server,
                    serverPath,
                    serverPath,
                    null,
                    "🖥",
                    string.Empty,
                    TransparentBrush,
                    MutedTextBrush,
                    $"{serverPath}\nExpand to see its shared folders.",
                    childrenLoaded: false);
            }

            internal static BrowserNode CreateDrive(string displayName, string path)
            {
                return new BrowserNode(
                    BrowserNodeKind.Drive,
                    displayName,
                    path,
                    null,
                    "▰",
                    string.Empty,
                    TransparentBrush,
                    MutedTextBrush,
                    path,
                    childrenLoaded: false);
            }

            internal static BrowserNode CreateFolder(
                string displayName,
                string path,
                string iconText)
            {
                return new BrowserNode(
                    BrowserNodeKind.Folder,
                    displayName,
                    path,
                    null,
                    iconText,
                    string.Empty,
                    TransparentBrush,
                    MutedTextBrush,
                    path,
                    childrenLoaded: false);
            }

            internal static BrowserNode CreateRecordingDay(
                string path,
                string displayName,
                string? acqPath,
                string statusText,
                WpfBrush statusBrush,
                WpfBrush statusTextBrush,
                string toolTipText)
            {
                return new BrowserNode(
                    BrowserNodeKind.RecordingDay,
                    displayName,
                    path,
                    acqPath,
                    "📁",
                    statusText,
                    statusBrush,
                    statusTextBrush,
                    toolTipText,
                    childrenLoaded: true);
            }

            internal static BrowserNode CreateMessage(string message)
            {
                return new BrowserNode(
                    BrowserNodeKind.Message,
                    message,
                    string.Empty,
                    null,
                    string.Empty,
                    string.Empty,
                    TransparentBrush,
                    MutedTextBrush,
                    message,
                    childrenLoaded: true);
            }

            private void SetField(
                ref bool field,
                bool value,
                [CallerMemberName] string? propertyName = null)
            {
                if (field == value)
                    return;

                field = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            }
        }

        internal enum BrowserNodeKind
        {
            Computer,
            Network,
            Server,
            Drive,
            Folder,
            RecordingDay,
            Message
        }
    }
}
