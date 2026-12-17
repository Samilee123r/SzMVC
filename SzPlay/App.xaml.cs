using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using WpfApplication = global::System.Windows.Application;
using WpfMessageBox = global::System.Windows.MessageBox;
using SzMainWindow = global::SzMVC.MainWindow;

namespace SzMVC
{
    public partial class App : WpfApplication
    {
        private bool isShowingUnhandledException;
        private bool isReturningToRecordingBrowser;

        protected override void OnStartup(StartupEventArgs e)
        {
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            base.OnStartup(e);

            OpenRecordingFromBrowser();
        }

        /// <summary>
        /// Shows the recording browser until a recording opens or the user cancels.
        /// A recording that fails to open shows its error and then returns to the
        /// browser, so the user can pick another recording (or retry the same one)
        /// without restarting the application.
        /// </summary>
        private void OpenRecordingFromBrowser()
        {
            while (true)
            {
                // No application window is open while the browser is shown.
                // Explicit shutdown keeps the application running when the browser
                // dialog, or a window left over from a failed attempt, closes.
                ShutdownMode = ShutdownMode.OnExplicitShutdown;

                string? acqPath = SzMainWindow.PromptForAcqFilePath();

                if (string.IsNullOrWhiteSpace(acqPath))
                {
                    Shutdown(0);
                    return;
                }

                Exception? startupError = TryStartRecording(acqPath);

                if (startupError == null)
                    return;

                ShowStartupFailure(
                    "SzPlay could not open this recording.\n\n" +
                    startupError.Message);
            }
        }

        /// <summary>
        /// Opens one recording. Returns null on success, or the exception that
        /// stopped startup after cleaning up everything the attempt created.
        /// </summary>
        private Exception? TryStartRecording(string acqPath)
        {
            Views.StartupLoadingController? loading = null;
            SzMainWindow? mainWindow = null;

            try
            {
                // This is the first application window shown after file selection.
                // Its independent dispatcher keeps every animation moving while the
                // main UI thread performs the existing synchronous startup work.
                loading = Views.StartupLoadingController.Start();
                loading.Report("Preparing application startup...", 1);

                mainWindow = new SzMainWindow(acqPath, loading);
                this.MainWindow = mainWindow;
                ShutdownMode = ShutdownMode.OnMainWindowClose;
                mainWindow.Show();

                return null;
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Could not open recording '{acqPath}': {ex}");
                loading?.Dispose();

                // Switch back before closing anything, so closing the failed
                // window cannot end the application.
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                CloseFailedMainWindow(mainWindow);

                return ex;
            }
        }

        /// <summary>
        /// Closes the main window left behind by a failed attempt so it does not stay
        /// in Application.Windows with its event handlers attached.
        /// </summary>
        private void CloseFailedMainWindow(SzMainWindow? constructedWindow)
        {
            // MainWindow registers itself as Application.MainWindow at the start of
            // its constructor, so a window whose constructor threw is still reachable
            // here even though the constructor never returned it.
            SzMainWindow? failedWindow = constructedWindow ?? (this.MainWindow as SzMainWindow);
            this.MainWindow = null;

            if (failedWindow == null)
                return;

            try
            {
                failedWindow.Close();
            }
            catch (InvalidOperationException ex)
            {
                Trace.TraceWarning($"Could not close the window from a failed startup: {ex.Message}");
            }
        }

        /// <summary>
        /// Asks before closing the current recording and reopening the original
        /// file browser. Declining leaves both recording windows open.
        /// </summary>
        internal void OpenNewFile(Window owner)
        {
            if (isReturningToRecordingBrowser || this.MainWindow is not SzMainWindow currentWindow)
                return;

            MessageBoxResult choice = WpfMessageBox.Show(
                owner,
                "Close the current recording and return to the file browser?",
                "Open New File",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);

            if (choice != MessageBoxResult.Yes)
                return;

            CloseWorkspaceAndOpenBrowser(currentWindow, null);
        }

        /// <summary>
        /// Reports a real startup failure and returns to the recording browser.
        /// Normal file changes use OpenNewFile instead.
        /// </summary>
        internal void ReturnToRecordingBrowser(SzMainWindow failedWindow, string message)
        {
            CloseWorkspaceAndOpenBrowser(failedWindow, message);
        }

        /// <summary>
        /// Closes both recording windows without shutting down the application,
        /// then opens the initial browser. Only a supplied error message produces
        /// an error dialog. The existing save-in-progress guard can cancel closing.
        /// </summary>
        private void CloseWorkspaceAndOpenBrowser(SzMainWindow currentWindow, string? errorMessage)
        {
            if (currentWindow == null)
                throw new ArgumentNullException(nameof(currentWindow));

            if (isReturningToRecordingBrowser)
                return;

            isReturningToRecordingBrowser = true;

            // Closing the main window must not shut the application down.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            try
            {
                currentWindow.Close();
            }
            catch (InvalidOperationException ex)
            {
                Trace.TraceWarning($"Could not close the current recording: {ex.Message}");
            }

            if (currentWindow.IsVisible)
            {
                // The close was cancelled (MainWindow cancels while a seizure save is
                // running). Keep the workspace and restore normal shutdown behavior.
                this.MainWindow = currentWindow;
                ShutdownMode = ShutdownMode.OnMainWindowClose;
                isReturningToRecordingBrowser = false;

                if (!string.IsNullOrWhiteSpace(errorMessage))
                {
                    WpfMessageBox.Show(
                        currentWindow,
                        errorMessage,
                        "Startup Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
                return;
            }

            if (ReferenceEquals(this.MainWindow, currentWindow))
                this.MainWindow = null;

            // Show the browser once the closed windows have finished tearing down,
            // and outside the current window's event handler.
            Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                new Action(() =>
                {
                    isReturningToRecordingBrowser = false;
                    if (!string.IsNullOrWhiteSpace(errorMessage))
                        ShowStartupFailure(errorMessage);

                    OpenRecordingFromBrowser();
                }));
        }

        private static void ShowStartupFailure(string message)
        {
            WpfMessageBox.Show(
                message +
                "\n\nChoose another recording, or select the same one to try again.",
                "Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }

        private void OnDispatcherUnhandledException(
            object sender,
            DispatcherUnhandledExceptionEventArgs e)
        {
            Trace.TraceError($"Unhandled UI exception: {e.Exception}");
            e.Handled = true;

            if (isShowingUnhandledException)
                return;

            isShowingUnhandledException = true;

            try
            {
                WpfMessageBox.Show(
                    "SzPlay encountered an error, but the application will remain open.\n\n" +
                    e.Exception.Message,
                    "Application Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch (Exception messageError)
            {
                Trace.TraceError($"Could not display the application error: {messageError}");
            }
            finally
            {
                isShowingUnhandledException = false;
            }
        }
    }
}