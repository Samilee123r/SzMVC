/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Abstract base class for all ViewModels in this application.
/// </summary>

using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SzMVC.ViewModels
{
    public abstract class BaseViewModel : INotifyPropertyChanged
    {
        /// <summary>
        /// The event the WPF binding engine subscribes to.
        /// When this fires, WPF reads the named property and updates any
        /// bound controls automatically.
        /// </summary>
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>
        /// Fires PropertyChanged for the named property.
        /// </summary>
        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        /// <summary>
        /// Stores a new value in a backing field and fires PropertyChanged,
        /// but only if the value actually changed.
        ///
        /// Returns true if the value changed (useful if callers need to
        /// do additional work only when a change actually occurred).
        /// </summary>
        protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }
    }
}
