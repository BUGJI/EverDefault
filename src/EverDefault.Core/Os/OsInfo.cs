using EverDefault.Core.Model;

namespace EverDefault.Core.Os
{
    /// <summary>Plain OS description. Detection lives in the platform layer (Registry).</summary>
    public sealed class OsInfo
    {
        public OsInfo()
        {
        }

        public OsInfo(int major, int minor, int build, string productName)
        {
            Major = major;
            Minor = minor;
            Build = build;
            ProductName = productName;
        }

        public int Major { get; private set; }

        public int Minor { get; private set; }

        public int Build { get; private set; }

        public string ProductName { get; private set; }

        public OsFamily Family
        {
            get
            {
                if (Major == 6 && Minor == 1) return OsFamily.Win7;
                if (Major == 6 && (Minor == 2 || Minor == 3)) return OsFamily.Win8;
                if (Major == 10 && Build >= 22000) return OsFamily.Win11;
                if (Major == 10) return OsFamily.Win10;
                return OsFamily.Unknown;
            }
        }

        /// <summary>True when this OS protects UserChoice with the hash mechanism.</summary>
        public bool RequiresUserChoiceHash
        {
            get { return Family == OsFamily.Win10 || Family == OsFamily.Win11; }
        }

        public override string ToString()
        {
            return string.Format("{0} ({1}.{2}.{3}, {4})", ProductName, Major, Minor, Build, Family);
        }
    }
}
