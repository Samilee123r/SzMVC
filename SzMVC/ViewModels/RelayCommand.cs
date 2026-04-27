/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts 
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Defines RelayCommand, a minimal ICommand implementation.
/// </summary>

using System;
using System.Windows.Input;

namespace SzMVC.ViewModels
{
    public sealed class RelayCommand : ICommand
    {
        /// <summary>
        /// The action to run when Execute() is called.
        /// </summary>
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

        /// <summary>
        /// Returns whether the command can run right now.
        /// </summary>
        public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

        /// <summary>
        /// Runs the command's action.
        /// </summary>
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
}
