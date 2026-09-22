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
                    "SzMVC could not open this recording.\n\n" +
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
        /// Called by MainWindow when startup fails after its constructor has already
        /// returned, for example when the video window cannot finish its first render.
        /// Closes the half-prepared workspace and shows the recording browser again.
        /// </summary>
        internal void ReturnToRecordingBrowser(SzMainWindow failedWindow, string message)
        {
            if (failedWindow == null)
                throw new ArgumentNullException(nameof(failedWindow));

            if (isReturningToRecordingBrowser)
                return;

            isReturningToRecordingBrowser = true;

            // Closing the main window must not shut the application down.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            try
            {
                failedWindow.Close();
            }
            catch (InvalidOperationException ex)
            {
                Trace.TraceWarning($"Could not close the window from a failed startup: {ex.Message}");
            }

            if (failedWindow.IsVisible)
            {
                // The close was cancelled (MainWindow cancels while a seizure save is
                // running). Keep the workspace and restore normal shutdown behavior.
                this.MainWindow = failedWindow;
                ShutdownMode = ShutdownMode.OnMainWindowClose;
                isReturningToRecordingBrowser = false;

                WpfMessageBox.Show(
                    failedWindow,
                    message,
                    "Startup Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            if (ReferenceEquals(this.MainWindow, failedWindow))
                this.MainWindow = null;

            // Show the browser once the closed windows have finished tearing down,
            // and outside the failed window's own startup method.
            Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                new Action(() =>
                {
                    isReturningToRecordingBrowser = false;
                    ShowStartupFailure(message);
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
                    "SzMVC encountered an error, but the application will remain open.\n\n" +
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
