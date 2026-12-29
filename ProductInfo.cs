using System.Reflection;

namespace WindowsAppsUninstaller;

public static class ProductInfo
{
    private static readonly Assembly Assembly = typeof(ProductInfo).Assembly;
    public static string Name { get; } = Assembly.GetCustomAttribute<AssemblyProductAttribute>()!.Product;
    public static string Publisher { get; } = Assembly.GetCustomAttribute<AssemblyCompanyAttribute>()!.Company;
    public static Uri Website { get; } = new("https://cloudcoresoft.com/");
}
