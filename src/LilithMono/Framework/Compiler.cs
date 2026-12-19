namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}
namespace System.Runtime.Versioning
{
    [AttributeUsage(AttributeTargets.All, AllowMultiple=true)]
    internal sealed class SupportedOSPlatformAttribute : Attribute
    {
        public SupportedOSPlatformAttribute(string platformName) { PlatformName = platformName; }
        public string PlatformName { get; }
    }
}
