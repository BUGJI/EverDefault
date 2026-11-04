using System;
using System.Collections.Generic;

namespace EverDefault.Core.Model
{
    /// <summary>
    /// A snapshot of one or more registry keys taken immediately before a namespace
    /// cleanup rule deletes them, so the change can be undone from the app.
    /// </summary>
    public sealed class NameSpaceBackup
    {
        public string Id { get; set; }

        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

        public string RuleName { get; set; }

        public string Summary { get; set; }

        public List<NameSpaceBackupKey> Keys { get; set; } = new List<NameSpaceBackupKey>();
    }

    public sealed class NameSpaceBackupKey
    {
        public string KeyPath { get; set; }

        public List<NameSpaceBackupValue> Values { get; set; } = new List<NameSpaceBackupValue>();
    }

    public sealed class NameSpaceBackupValue
    {
        public string Name { get; set; }

        public string Kind { get; set; }

        public string Data { get; set; }
    }
}
