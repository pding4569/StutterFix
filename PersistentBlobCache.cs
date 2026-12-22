using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace StutterFix
{
    // Only this cache's 64-hex .sfc files are managed. All failures are misses.
    internal sealed class PersistentBlobCache
    {
        private readonly string root;
        private readonly long quota;
        private static readonly object writer=new object();
        private long known=-1;   // 폴더 안 .sfc 총 크기. 처음 쓸 때 한 번만 센다(쓸 때마다 폴더를 훑고 정렬하던 것을 없앰)
        private long Scan(object _){long t=0;try{foreach(var f in new DirectoryInfo(root).GetFiles("*.sfc"))if(Valid(Path.GetFileNameWithoutExtension(f.Name)))t+=f.Length;}catch{}return t;}
        private const int Maximum=64*1024*1024, Header=104, Magic=0x32434653;   // v2: 64비트 빠른 검사합(관리 SHA-256 은 읽기마다 수백 MB 를 해시해 느렸다)
        internal PersistentBlobCache(string directory,long capacityBytes)
        {root=Path.GetFullPath(directory);quota=Math.Max(1024,capacityBytes);}
        // 맵을 여는 동안만: 그림 하나의 키를 4~5번 만드는데 그때마다 파일 정보를 다시 물었다(PLUM 첫 열기 작업 스레드 시간의 11%).
        // 처음 물은 값을 쓴다. 그림을 읽기 전의 값이라, 읽은 뒤에 바뀐 파일의 정보로 옛 내용을 적는 일도 없다.
        private static volatile Session session; internal static long IdentHits,ListMisses; internal static double ListMs; internal static int ListFiles; internal static bool UseList=true;
        internal static void IdentBegin(){session=new Session();ListMisses=0;}
        internal static void IdentEnd(){session=null;}
        private sealed class Session
        {
            internal readonly System.Collections.Concurrent.ConcurrentDictionary<string,string> Ident=new System.Collections.Concurrent.ConcurrentDictionary<string,string>(StringComparer.Ordinal);
            internal readonly object Lock=new object();internal volatile string Root;
            internal System.Collections.Concurrent.ConcurrentDictionary<string,(long Length,long Ticks)> Files;   // Length -2: 이번에 우리가 쓴 것(디스크에 물어본다). null: 목록을 못 읽음
        }
        // 맵을 여는 동안은 캐시 폴더 목록을 한 번만 읽어 둔다. 첫 열기에는 그림 수천 장이 모두 '없는 파일'인데, 없는 파일을 열어 볼 때마다
        // Mono 의 FileStream 이 폴더인지부터 조회해 디스크를 두드렸다(PLUM 첫 열기 작업 스레드 시간의 23~37%). 목록에 없으면 바로 없는 것으로 본다.
        // 목록이 낡아도(다른 프로그램이 지우거나 더함) 결과는 '캐시 없음'이나 원래 조회와 같아 안전하다.
        private System.Collections.Concurrent.ConcurrentDictionary<string,(long Length,long Ticks)> Listing()
        {
            var s=session;if(s==null||!UseList)return null;
            if(s.Root==null)lock(s.Lock)if(s.Root==null)
            {
                long t0=System.Diagnostics.Stopwatch.GetTimestamp();try{s.Files=ReadListing(root);}catch{s.Files=null;}
                ListMs=(System.Diagnostics.Stopwatch.GetTimestamp()-t0)*1000.0/System.Diagnostics.Stopwatch.Frequency;ListFiles=s.Files!=null?s.Files.Count:-1;s.Root=root;
            }
            return string.Equals(s.Root,root,StringComparison.Ordinal)?s.Files:null;
        }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential,Pack=4)] private unsafe struct FindData
        {internal uint Attr;internal long Created,Accessed,Written;internal uint SizeHigh,SizeLow,R0,R1;internal fixed char Name[260];internal fixed char Short[14];internal uint X0,X1,X2;}
        [System.Runtime.InteropServices.DllImport("kernel32",CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true,ExactSpelling=true)] private static extern unsafe IntPtr FindFirstFileExW(string name,int level,FindData* data,int op,IntPtr filter,int flags);
        [System.Runtime.InteropServices.DllImport("kernel32",ExactSpelling=true)] private static extern unsafe int FindNextFileW(IntPtr h,FindData* data);
        [System.Runtime.InteropServices.DllImport("kernel32",ExactSpelling=true)] private static extern int FindClose(IntPtr h);
        private static unsafe System.Collections.Concurrent.ConcurrentDictionary<string,(long Length,long Ticks)> ReadListing(string root)
        {
            var map=new System.Collections.Concurrent.ConcurrentDictionary<string,(long Length,long Ticks)>(StringComparer.Ordinal);
            FindData d;IntPtr h=FindFirstFileExW(Path.Combine(root,"*.sfc"),1,&d,0,IntPtr.Zero,2);   // 짧은 이름 빼고, 크게 묶어 읽기
            if(h==new IntPtr(-1)){int e=System.Runtime.InteropServices.Marshal.GetLastWin32Error();return e==2||e==3?map:null;}   // 파일·폴더 없음 = 빈 캐시
            try
            {
                do
                {
                    char* n=d.Name;int len=0;while(len<69&&n[len]!=0)len++;
                    if(len!=68||n[64]!='.'||(d.Attr&16)!=0)continue;
                    map[new string(n,0,64)]=((long)d.SizeHigh<<32|d.SizeLow,DateTime.FromFileTimeUtc(d.Written).Ticks);
                }while(FindNextFileW(h,&d)!=0);
                return map;
            }
            finally{FindClose(h);}
        }
        internal static string Key(string file,string variant)
        {
            var memo=session?.Ident;string id;
            if(memo==null||!memo.TryGetValue(file,out id))
            {
                var info=new FileInfo(file);if(!info.Exists)throw new FileNotFoundException();
                id=info.FullName.ToUpperInvariant()+"\n"+info.Length+"\n"+info.LastWriteTimeUtc.Ticks+"\n";if(memo!=null)memo[file]=id;
            }
            else System.Threading.Interlocked.Increment(ref IdentHits);
            string value=id+variant;
            using(var sha=SHA256.Create())return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(value)));
        }
        private static string Hex(byte[] bytes)=>BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant();
        // 8바이트씩 섞는 64비트 검사합. 손상·잘림을 잡는 용도이지 보안용이 아니다(키는 SHA-256, 파일은 우리 폴더에만 있다).
        private static ulong Sum(byte[] data)=>Sum(data,data.Length);
        private static unsafe ulong Sum(byte[] data,int n)
        {
            ulong h=0x9E3779B97F4A7C15UL^(ulong)n;int i=0;
            fixed(byte* p=data)
            {
                for(;i+8<=n;i+=8){ulong v=*(ulong*)(p+i);h=(h^v)*0xFF51AFD7ED558CCDUL;h^=h>>29;}
                for(;i<n;i++){h=(h^p[i])*0x100000001B3UL;}
            }
            h^=h>>32;h*=0xC4CEB9FE1A85EC53UL;h^=h>>29;return h;
        }
        private static bool Valid(string key)
        {if(key==null||key.Length!=64)return false;foreach(char c in key)if(!(c>='0'&&c<='9'||c>='a'&&c<='f'))return false;return true;}
        private string FilePath(string key)=>Path.Combine(root,key+".sfc");
        // 파일 크기만(읽지 않음). 없으면 -1
        internal long Length(string key){if(!Valid(key))return -1;CacheWriter.Settle(key);var list=Listing();if(list!=null){if(!list.TryGetValue(key,out var e))return -1;if(e.Length>=0)return e.Length;}try{var f=new FileInfo(FilePath(key));return f.Exists?f.Length:-1;}catch{return -1;}}
        internal (long Length, long Ticks) Stamp(string key)
        {
            if (!Valid(key)) return default;
            CacheWriter.Settle(key);
            var list = Listing(); if (list != null) { if (!list.TryGetValue(key, out var e)) return default; if (e.Length >= 0) return e; }
            try
            {
                var file = new FileInfo(FilePath(key));
                return (file.Length, file.LastWriteTimeUtc.Ticks);
            }
            catch { return default; }
        }
        internal bool TryRead(string key,out byte[] bytes)
        {
            bytes=null;if(!Valid(key))return false;CacheWriter.Settle(key);
            var list=Listing();if(list!=null&&!list.ContainsKey(key)){System.Threading.Interlocked.Increment(ref ListMisses);return false;}
            try
            {
                string path=FilePath(key);
                using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete))
                using(var reader=new BinaryReader(stream))
                {
                    if(stream.Length<Header||reader.ReadInt32()!=Magic)return false;
                    int size=reader.ReadInt32();if(size<0||size>Maximum||stream.Length!=Header+(long)size)return false;
                    if(Encoding.ASCII.GetString(reader.ReadBytes(64))!=key)return false;
                    ulong expected=reader.ReadUInt64();reader.ReadBytes(24);
                    var data=reader.ReadBytes(size);
                    if(data.Length!=size||Sum(data)!=expected)return false;
                    bytes=data;
                }
                return true;
            }
            catch{return false;}
        }
        internal bool Write(string key,byte[] bytes)=>bytes!=null&&Write(key,bytes,bytes.Length);
        internal bool Write(string key,byte[] bytes,int count)   // 앞 count 바이트만
        {
            if(!Valid(key)||bytes==null||count<0||count>bytes.Length||count>Maximum||(long)count+Header>quota)return false;
            string temporary=null;
            lock(writer)
            try
            {
                Directory.CreateDirectory(root);
                string path=FilePath(key);
                if(known<0)known=Scan(null);
                long total=known;
                if(File.Exists(path))total-=new FileInfo(path).Length;
                if(total+(long)count+Header>quota)
                {
                    var files=new DirectoryInfo(root).GetFiles("*.sfc");
                    Array.Sort(files,(a,b)=>a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                    total=0;foreach(var f in files)if(Valid(Path.GetFileNameWithoutExtension(f.Name)))total+=f.Length;
                    if(File.Exists(path))total-=new FileInfo(path).Length;
                    foreach(var f in files)
                    {
                        if(total+(long)count+Header<=quota)break;
                        if(!Valid(Path.GetFileNameWithoutExtension(f.Name)))continue;
                        if(string.Equals(f.FullName,path,StringComparison.OrdinalIgnoreCase))continue;
                        long length=f.Length;f.Delete();total-=length;
                    }
                    known=total+(File.Exists(path)?new FileInfo(path).Length:0);
                }
                if(total+(long)count+Header>quota)return false;
                temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
                using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                using(var w=new BinaryWriter(stream))
                {w.Write(Magic);w.Write(count);w.Write(Encoding.ASCII.GetBytes(key));w.Write(Sum(bytes,count));w.Write(new byte[24]);w.Write(bytes,0,count);}
                long old=File.Exists(path)?new FileInfo(path).Length:0;
                if(old>0)File.Replace(temporary,path,null);else File.Move(temporary,path);
                known+=Header+(long)count-old;temporary=null;
                var s=session;if(s!=null&&s.Root!=null&&s.Files!=null&&string.Equals(s.Root,root,StringComparison.Ordinal))s.Files[key]=(-2,0);   // 목록에 없던 것이 생김: 크기는 디스크에 묻는다
                return true;
            }
            catch{return false;}
            finally{if(temporary!=null)try{File.Delete(temporary);}catch{}}
        }
    }
}
