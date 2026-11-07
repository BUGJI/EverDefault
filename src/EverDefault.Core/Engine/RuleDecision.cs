using CoreRule = EverDefault.Core.Model.RuleBase;

namespace EverDefault.Core.Engine
{
    public sealed class ConflictReport
    {
        public CoreRule First { get; set; }

        public CoreRule Second { get; set; }

        public string Description { get; set; }

        public override string ToString()
        {
            return string.Format("{0} <-> {1}: {2}", First != null ? First.Name : "?",
                Second != null ? Second.Name : "?", Description);
        }
    }
}
