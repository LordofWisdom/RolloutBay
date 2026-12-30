using System.Runtime.InteropServices;

namespace RolloutBay.Infrastructure.Sources;

/// <summary>
/// Reads the product details stored inside an MSI file. The file is only opened as a database; nothing in it runs.
/// Windows registers the app under this name, while the name of the file can be anything.
/// </summary>
public static class MsiProperties
{
    private const int ErrorSuccess = 0;
    private const int ErrorMoreData = 234;

    public static (string? ProductName, string? Manufacturer, string? ProductVersion) Read(string msiPath)
    {
        // 0 = MSIDBOPEN_READONLY
        if (MsiOpenDatabaseW(msiPath, IntPtr.Zero, out var database) != ErrorSuccess)
        {
            return default;
        }

        try
        {
            return (ReadProperty(database, "ProductName"), ReadProperty(database, "Manufacturer"), ReadProperty(database, "ProductVersion"));
        }
        finally
        {
            _ = MsiCloseHandle(database);
        }
    }

    private static string? ReadProperty(uint database, string name)
    {
        // The names are constants of this class, so the query contains no outside text.
        if (MsiDatabaseOpenViewW(database, $"SELECT `Value` FROM `Property` WHERE `Property` = '{name}'", out var view) != ErrorSuccess)
        {
            return null;
        }

        uint record = 0;
        try
        {
            if (MsiViewExecute(view, 0) != ErrorSuccess || MsiViewFetch(view, out record) != ErrorSuccess)
            {
                return null;
            }

            var buffer = new char[256];
            var length = buffer.Length;
            var result = MsiRecordGetStringW(record, 1, buffer, ref length);
            if (result == ErrorMoreData)
            {
                buffer = new char[++length];
                result = MsiRecordGetStringW(record, 1, buffer, ref length);
            }

            return result == ErrorSuccess ? new string(buffer, 0, length) : null;
        }
        finally
        {
            if (record != 0)
            {
                _ = MsiCloseHandle(record);
            }

            _ = MsiCloseHandle(view);
        }
    }

    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MsiOpenDatabaseW(string path, IntPtr persist, out uint database);

    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MsiDatabaseOpenViewW(uint database, string query, out uint view);

    [DllImport("msi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MsiViewExecute(uint view, uint record);

    [DllImport("msi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MsiViewFetch(uint view, out uint record);

    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MsiRecordGetStringW(uint record, uint field, [Out] char[] value, ref int length);

    [DllImport("msi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MsiCloseHandle(uint handle);
}
