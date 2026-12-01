using System;
using System.IO;
using EverestGameHost;

var mods = Path.Combine(Path.GetTempPath(), "everest-mod-guard-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(mods);
try
{
    BootOnlyMods.Validate(mods);
    Directory.CreateDirectory(Path.Combine(mods,"Cache"));
    foreach(var name in new[]{"blacklist.txt","modoptionsorder.txt","updaterblacklist.txt","favorites.txt"})
        File.WriteAllText(Path.Combine(mods,name),"# Generated Everest configuration\nSomeMod.zip\n");
    BootOnlyMods.Validate(mods);
    // Cache is reserved and excluded from Everest's top-level mod enumeration.
    File.WriteAllText(Path.Combine(mods,"Cache","cached.txt"),"cache");
    BootOnlyMods.Validate(mods);
    foreach(var name in new[]{"Hyperline.zip","stray.bin","mod.dll","unknown.txt"})
    {
        string path=Path.Combine(mods,name);
        File.WriteAllText(path,"fixture");
        Reject(name);
        File.Delete(path);
    }
    string folder=Path.Combine(mods,"UnpackedMod");
    Directory.CreateDirectory(folder);
    Reject("UnpackedMod");
    Directory.Delete(folder);
    string config=Path.Combine(mods,"blacklist.txt");
    File.Delete(config);
    Directory.CreateDirectory(config);
    Reject("blacklist.txt");
    Directory.Delete(config);
    File.WriteAllText(config,"# config");
    Directory.Delete(Path.Combine(mods,"Cache"),true);
    File.WriteAllText(Path.Combine(mods,"Cache"),"not a directory");
    Reject("Cache");
    File.Delete(Path.Combine(mods,"Cache"));
    Directory.CreateDirectory(Path.Combine(mods,"Cache"));
    if (!OperatingSystem.IsWindows())
    {
        File.Delete(config);
        File.CreateSymbolicLink(config,Path.Combine(mods,"favorites.txt"));
        Reject("blacklist.txt");
        File.Delete(config);
        File.WriteAllText(config,"# config");
    }
    BootOnlyMods.Validate(mods);
    Console.WriteLine("PASS: fresh launch, repeated launches, config/cache preservation, and rejection of actual mods and misleading entries");
}
finally { Directory.Delete(mods,true); }

void Reject(string expected)
{
    try { BootOnlyMods.Validate(mods); }
    catch (InvalidOperationException e) when (e.Message.Contains(expected,StringComparison.Ordinal)) { return; }
    throw new Exception("Expected rejection of "+expected);
}
