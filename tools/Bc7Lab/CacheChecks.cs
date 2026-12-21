#nullable enable
// Compile the actual cache code; isolate tests from the user's cache and game dependencies.
namespace UnityEngine { }
namespace StutterFix
{
    static class Lg {internal static void I(string _) {}}
    static class PngDecoder {internal const int FormatRGB24=3,FormatRGBA32=4,FormatARGB32=5;}
}
static class CacheChecks
{
    internal static void Run(string output)
    {
        Exception? lastFailure=null;
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> handler=(_,e)=>lastFailure=e.Exception;
        AppDomain.CurrentDomain.FirstChanceException+=handler;
        void Check(bool b,string s){if(!b)throw new InvalidOperationException("Cache: "+s,lastFailure);}
        bool Unpack(byte[] b,out int count)=>StutterFix.AssetDiskCache.UnpackBc7(b,out _,out _,out _,out _,out _,out _,out _,out _,out count,out _);
        string folder=Path.Combine(output,"cache-fixture");Directory.CreateDirectory(folder);
        string input=Path.Combine(folder,"input.bin");File.WriteAllText(input,"BC7 cache fixture");
        var store=new StutterFix.PersistentBlobCache(Path.Combine(folder,"store"),16L<<20);
        StutterFix.AssetDiskCache.Store=store;
        StutterFix.AssetDiskCache.Codec=StutterFix.AssetDiskCache.Bc7Codec;
        string key=StutterFix.AssetDiskCache.Bc7Key(input);
        Check(key==StutterFix.PersistentBlobCache.Key(input,"bc7-v3/"+StutterFix.AssetDiskCache.Bc7Codec),"original key preserved");
        StutterFix.AssetDiskCache.Codec="unrelated-new-dll-hash";
        Check(key==StutterFix.AssetDiskCache.Bc7Key(input),"DLL rebuild keeps BC7 key");
        Check(key!=StutterFix.AssetDiskCache.Bc7Key(input,2048),"side key distinct");
        void Entry(string label) {
            input=Path.Combine(folder,label+"-"+Guid.NewGuid().ToString("N")+".bin");File.WriteAllText(input,"cache fixture");key=StutterFix.AssetDiskCache.Bc7Key(input);
        }
        // Existing successful raw and RLE payload formats remain accepted byte for byte.
        var data=new byte[1024*1024];new Random(17).NextBytes(data);
        foreach(bool compress in new[]{false,true}) {
            Entry(compress?"rle":"raw");
            if(compress)Array.Clear(data);
            byte[] good=StutterFix.AssetDiskCache.PackBc7(1024,1024,4,1,false,0,0,data);
            Check(Unpack(good,out int count)&&count==data.Length,"successful payload accepted");Check(store.Write(key,good),"write success");
            Check(StutterFix.AssetDiskCache.HasBc7(input)&&!StutterFix.AssetDiskCache.IsBc7Reject(input),"successful entry reusable");
        }
        foreach(int oldSize in new[]{28,36}) {
            Entry("stale"+oldSize);
            using var ms=new MemoryStream();using var bw=new BinaryWriter(ms);
            bw.Write(oldSize==28?0x38434253:0x39434253);bw.Write(1024);bw.Write(1024);bw.Write(4);bw.Write(1f);bw.Write(0);
            if(oldSize==36){bw.Write(0);bw.Write(0);}bw.Write(0);byte[] stale=ms.ToArray();Check(stale.Length==oldSize,"old fixture size");
            Check(store.Write(key,stale),"write stale");Check(!Unpack(stale,out _),"old reject is stale");
            Check(!StutterFix.AssetDiskCache.HasBc7(input)&&!StutterFix.AssetDiskCache.IsBc7Reject(input)&&StutterFix.AssetDiskCache.Bc7Length(input)<0,"all planners retry stale entry");
        }
        foreach(bool low in new[]{false,true}) {
            Entry(low?"low":"high");
            byte[] reject=StutterFix.AssetDiskCache.PackBc7Reject(1024,1024,4,low);
            Check(Unpack(reject,out int count)&&count==0,"current reject accepted");Check(store.Write(key,reject),"write reject");
            Check(StutterFix.AssetDiskCache.HasBc7(input)&&StutterFix.AssetDiskCache.IsBc7Reject(input)&&StutterFix.AssetDiskCache.IsBc7RejectLow(input)==low,"current reject planners");
            byte[] bad=(byte[])reject.Clone();bad[36]++;Check(!Unpack(bad,out _),"wrong encoder revision rejected");
        }
        StutterFix.AssetDiskCache.Store=null;
        AppDomain.CurrentDomain.FirstChanceException-=handler;
        File.WriteAllText(Path.Combine(output,"cache-selftest.json"),"{\"Passed\":true,\"Cases\":[\"legacy-key\",\"DLL-hash-independent\",\"side-key\",\"raw-success\",\"RLE-success\",\"old-high-retry\",\"old-low-retry\",\"current-high\",\"current-low\",\"wrong-revision\"]}");
    }
}
