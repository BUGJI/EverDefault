using System;

namespace EverDefault.Core.Model
{
    public sealed class BaselineRecord
    {
        public Guid RuleId { get; set; }

        public string KeyPath { get; set; }

        public string ValueName { get; set; }

        // Keep the existing JSON boolean. An omitted member is not an explicit
        // negative observation. The method is deliberately not a wire property.
        private bool? _exists;
        public bool Exists { get => _exists.GetValueOrDefault(); set => _exists = value; }
        public bool HasExistenceState() => _exists.HasValue;

        public string ValueKind { get; set; }

        public string Data { get; set; }

        public long KeyLastWriteTimeUtc { get; set; }

        public DateTime CapturedUtc { get; set; } = DateTime.UtcNow;
    }
}
