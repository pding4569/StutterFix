using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

// 네이티브 GPU 시험과 별도로 실제 배포 어셈블리의 내장 파일과 상태 ABI를 검사한다.
try
{
    string root = Path.GetFullPath(args[0]);
    string native = Path.Combine(root, "native", "sfnative.dll");
    string expected = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(native)));
    string game = @"D:\SteamLibrary\steamapps\common\A Dance of Fire and Ice\A Dance of Fire and Ice_Data\Managed";
    AppDomain.CurrentDomain.AssemblyResolve += (_, e) => {
        string name = new AssemblyName(e.Name).Name + ".dll";
        foreach (var dir in new[] { game, Path.Combine(game, "UnityModManager") })
        { string path = Path.Combine(dir, name); if (File.Exists(path)) return Assembly.LoadFrom(path); }
        return null;
    };
    foreach (string edition in args.Length > 1 ? args.Skip(1) : new[] { "Player", "Dev", "PlayerAuto" })
    {
        var asm = Assembly.LoadFile(Path.Combine(root, edition, "StutterFix.dll"));
        using var stream = asm.GetManifestResourceStream("StutterFix.sfnative.dll") ?? throw new Exception("내장 네이티브 없음");
        string actual = Convert.ToHexString(SHA256.HashData(stream));
        if (expected != actual) throw new Exception(edition + " 내장 네이티브 SHA256 불일치");
        Type status = asm.GetType("StutterFix.TwoScale+NativeStatus", true)!;
        if (Marshal.SizeOf(status) != 152 || Marshal.OffsetOf(status, "fullRatio").ToInt32() != 16 || Marshal.OffsetOf(status, "resources").ToInt32() != 112 || Marshal.OffsetOf(status, "smallCount").ToInt32() != 144)
            throw new Exception(edition + " 상태 ABI 불일치");
        Type feature = asm.GetType("StutterFix.TwoScale", true)!;
        bool command = feature.GetMethod("Command", BindingFlags.Static | BindingFlags.NonPublic) != null;
        if (command != (edition == "PlayerAuto")) throw new Exception(edition + " 자동 시험 명령 포함 범위 오류");
        Console.WriteLine($"{edition}: embeddedSHA256={actual} NativeStatus=152 AUTOTESTCommand={command}");
    }
    return 0;
}
catch (Exception ex) { Console.Error.WriteLine("FAIL " + ex); return 1; }
