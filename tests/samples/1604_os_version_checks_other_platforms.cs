// OperatingSystem's version checks for the platforms a desktop program never runs on are false
// (the framework's macOS crypto asks IsIOSVersionAtLeast next to IsMacOSVersionAtLeast, #449).
Console.WriteLine(OperatingSystem.IsIOSVersionAtLeast(13));
Console.WriteLine(OperatingSystem.IsIOSVersionAtLeast(0, 0, 0));
Console.WriteLine(OperatingSystem.IsMacCatalystVersionAtLeast(13, 1));
Console.WriteLine(OperatingSystem.IsTvOSVersionAtLeast(13, 0, 1));
Console.WriteLine(OperatingSystem.IsWatchOSVersionAtLeast(6));
Console.WriteLine(OperatingSystem.IsAndroidVersionAtLeast(21, 0, 0, 0));
Console.WriteLine(OperatingSystem.IsFreeBSDVersionAtLeast(12, 1));
