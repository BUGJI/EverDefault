using System;

namespace EverDefault.Registry.Watching
{
    /// <summary>Classifies why opening or watching a registry key failed.</summary>
    public enum RegistryWatchFailureKind
    {
        None = 0,
        KeyNotFound = 1,
        AccessDenied = 2,
        InvalidHandle = 3,
        NotificationFailed = 4,
        Other = 5
    }

    /// <summary>Typed registry watch failure carrying the Win32 error and affected key.</summary>
    public sealed class RegistryWatchException : Exception
    {
        public RegistryWatchException(
            RegistryWatchFailureKind kind,
            string keyPath,
            int win32Error,
            string message,
            Exception inner = null)
            : base(message, inner)
        {
            Kind = kind;
            KeyPath = keyPath ?? string.Empty;
            Win32Error = win32Error;
        }

        public RegistryWatchFailureKind Kind { get; private set; }

        public string KeyPath { get; private set; }

        public int Win32Error { get; private set; }
    }
}
