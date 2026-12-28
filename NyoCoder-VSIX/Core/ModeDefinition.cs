namespace NyoCoder
{
    public enum ModeToolPolicy
    {
        All,
        AllowList
    }

    /// <summary>
    /// Resolved mode definition used at runtime and in the options UI.
    /// </summary>
    public class ModeDefinition
    {
        public string Id { get; set; }
        public string Provider { get; set; }
        public string Model { get; set; }
        public string ReasoningEffort { get; set; }
        public string DisplayName { get; set; }
        /// <summary>Empty for built-ins means use embedded default prompt.</summary>
        public string SystemPrompt { get; set; }
        public ModeToolPolicy ToolPolicy { get; set; }
        public string[] Tools { get; set; }
        public bool IsBuiltIn { get; set; }

        /// <summary>Background tool calls that may run at once in this mode; 0 turns them off.</summary>
        public int MaxBackgroundJobs { get; set; }

        public ModeDefinition Clone()
        {
            var copy = (ModeDefinition)MemberwiseClone();
            if (Tools != null)
                copy.Tools = (string[])Tools.Clone();
            return copy;
        }
    }
}
