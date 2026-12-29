// GameShape 의 확인 값을 게임 DLL 파일에서 계산한다: gameshape <Managed 폴더> <Assembly-CSharp.dll> [...]   (게임을 켜지 않는다)
// 둘째 DLL 부터는 첫째와 달라진 줄 수도 보여 준다. 값은 GameShape.cs 의 ...Want 에 적는다.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using StutterFix;

class ffxPlusBase { }   // GameShape.Same 이 쓰는 이름만 채운다(여기서는 부르지 않음)

static class Program
{
    static void Main(string[] a)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string managed = a[0];
        foreach (var path in a.Skip(1))
        {
            var ctx = new AssemblyLoadContext(path, true);
            ctx.Resolving += (c, n) => { var p = Path.Combine(managed, n.Name + ".dll"); return File.Exists(p) ? c.LoadFromAssemblyPath(p) : null; };
            var m = ctx.LoadFromAssemblyPath(Path.GetFullPath(path)).ManifestModule;
            Console.WriteLine(path + "\n  판 " + m.ModuleVersionId + (GameShape.Known(m) ? " (확인한 판)" : ""));
            foreach (var (name, make, want) in new (string, Func<Module, ulong>, ulong)[] { ("DecodeWant", GameShape.DecodeHash, GameShape.DecodeWant), ("SplitWant", GameShape.SplitHash, GameShape.SplitWant), ("MoveStartWant", GameShape.MoveStartHash, GameShape.MoveStartWant), ("AdvWant", GameShape.AdvHash, GameShape.AdvWant) })
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try { ulong v = make(m); Console.WriteLine($"  {name} = 0x{v:X16}UL {(v == want ? "같음" : "다름")} {sw.ElapsedMilliseconds}ms"); }
                catch (Exception ex) { Console.WriteLine($"  {name}: {ex.GetType().Name} {ex.Message}"); }
            }
            GameShape.Drop();
        }
    }
}
