using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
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

        private CancellationTokenSource browserCancellation = new CancellationTokenSource();
        private int activeFolderLoads;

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
            node.Children.Add(BrowserNode.CreateMessage("Loading..."));
            BeginFolderLoad(currentBrowser);

            try
            {
                IReadOnlyList<BrowserNode> children = await Task.Run(
                    () => node.IsComputer
                        ? BuildDriveNodes(currentBrowser.Token)
                        : BuildDirectoryNodes(node.FullPath, currentBrowser.Token),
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
                bool isFullyComplete = completePercent >= 99.999;
                string reviewText = isFullyComplete
                    ? "Seizure file • 100% complete"
                    : $"Seizure file • {completePercent.ToString("0.#", CultureInfo.InvariantCulture)}% complete";

                return BrowserNode.CreateRecordingDay(
                    folder,
                    folderName,
                    acqPath,
                    reviewText,
                    isFullyComplete ? CompleteDotBrush : IncompleteDotBrush,
                    isFullyComplete ? CompleteTextBrush : IncompleteTextBrush,
                    $"{folder}\nACQ: {Path.GetFileName(acqPath)}\nSeizure file: {Path.GetFileName(currentSummaryPath)}\nReview: {completePercent.ToString("0.#", CultureInfo.InvariantCulture)}%");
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
                    "Expand drives and folders, then select a recording date.";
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
            Drive,
            Folder,
            RecordingDay,
            Message
        }
    }
}
