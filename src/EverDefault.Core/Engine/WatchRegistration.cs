using System.Collections.Generic;

namespace EverDefault.Core.Engine
{
    public sealed class WatchRegistration
    {
        public string KeyPath { get; set; }

        public bool Recursive { get; set; } = true;

        public override string ToString()
        {
            return KeyPath + (Recursive ? " (subtree)" : string.Empty);
        }
    }
}
