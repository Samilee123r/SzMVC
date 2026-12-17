/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Defines RelayCommand (parameter-less) and RelayCommand&lt;T&gt; (typed parameter),
/// two minimal ICommand implementations used throughout the application.
/// </summary>

using System;
using System.Windows.Input;

namespace SzMVC.ViewModels
{
    /// <summary>
    /// Parameter-less ICommand implementation.
    /// Use this for commands that require no data from the View (skip, toggle, etc.).
    /// </summary>
    public sealed class RelayCommand : ICommand
    {
        /// <summary>The action to run when Execute() is called.</summary>
        private readonly Action _execute;

        /// <summary>
        /// Optional delegate that determines whether the command is available.
        /// If null, the command is always enabled (CanExecute returns true).
        /// </summary>
        private readonly Func<bool>? _canExecute;

        /// <param name="execute">Action to run on Execute. Must not be null.</param>
        /// <param name="canExecute">Optional availability check. Null means always enabled.</param>
        public RelayCommand(Action execute, Func<bool>? canExecute = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
        }

        /// <summary>Returns whether the command can run right now.</summary>
        public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

        /// <summary>Runs the command's action.</summary>
        public void Execute(object? parameter) => _execute();

        /// <summary>
        /// Hooks into WPF's CommandManager so CanExecute is re-evaluated
        /// automatically whenever the UI state changes.
        /// </summary>
        public event EventHandler? CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }
    }

    /// <summary>
    /// Typed ICommand implementation for commands that receive a strongly-typed
    /// parameter from the View (e.g. SeizureCapturePoint from EEGPlot).
    ///
    /// WPF's command infrastructure calls CanExecute(null) during its periodic
    /// re-query cycles.  The null branch in CanExecute below intentionally returns
    /// true when T is a reference type (default(T) == null) so the button stays
    /// enabled between real invocations.  When T is a value type default(T) != null,
    /// so passing null correctly disables the command.
    /// </summary>
    public sealed class RelayCommand<T> : ICommand
    {
        private readonly Action<T> _execute;
        private readonly Func<T, bool>? _canExecute;

        /// <param name="execute">Action to run on Execute. Must not be null.</param>
        /// <param name="canExecute">Optional availability check. Null means always enabled.</param>
        public RelayCommand(Action<T> execute, Func<T, bool>? canExecute = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
        }

        /// <inheritdoc/>
        public bool CanExecute(object? parameter)
        {
            if (parameter is T typed)
                return _canExecute?.Invoke(typed) ?? true;

            // WPF passes null during periodic re-query; keep the command enabled
            // for reference types so the button is not incorrectly greyed out.
            return parameter == null && default(T) == null;
        }

        public void Execute(object? parameter)
        {
            if (parameter is T typed)
                _execute(typed);
        }

        public event EventHandler? CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }
    }
}
