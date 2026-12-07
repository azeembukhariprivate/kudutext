namespace Kudutext.Core
{
    /// <summary>This app's own details, next to the shared AppInfo from kudu-common.</summary>
    public static partial class AppInfo
    {
        public const string Name = "KUDUTEXT";
        public const string RepoName = "kudutext";
        /// <summary>What a new portable copy doesn't bring from this PC (it's made again when needed).</summary>
        public static readonly string[] PortableLeaveOut = { "models", "ffmpeg" };
    }
}
