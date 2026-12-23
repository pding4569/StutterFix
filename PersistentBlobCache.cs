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
        private long Scan(object _){var l=Folder(root);if(l!=null)return l.Total();long t=0;try{foreach(var f in new DirectoryInfo(root).GetFiles("*.sfc"))if(Valid(Path.GetFileNameWithoutExtension(f.Name)))t+=f.Length;}catch{}return t;}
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
            internal readonly System.Collections.Concurrent.ConcurrentDictionary<string,DateTime> Times=new System.Collections.Concurrent.ConcurrentDictionary<string,DateTime>(StringComparer.Ordinal);
        }
        // 캐시 폴더 목록(실행 내내 하나). 첫 열기에는 그림 수천 장이 모두 '없는 파일'인데, 없는 파일을 열어 볼 때마다
        // Mono 의 FileStream 이 폴더인지부터 조회해 디스크를 두드렸다(PLUM 첫 열기 작업 스레드 시간의 23~37%). 목록에 없으면 바로 없는 것으로 본다.
        // 예전에는 맵을 열 때마다 다시 읽었다(2만 6천 개 45ms). 이제 모드가 켜지며 용량을 셀 때 한 번 읽고, 우리가 쓰고 지운 것만 고친다.
        // 목록이 낡아도(다른 프로그램이 지우거나 더함) 결과는 '캐시 없음'이나 원래 조회와 같아 안전하다. 읽으려다 없으면 목록에서도 뺀다.
        internal sealed class FolderList
        {
            internal string Root;internal bool Ok;
            private readonly System.Collections.Generic.Dictionary<(ulong,ulong),(long Length,long Ticks)> map=new System.Collections.Generic.Dictionary<(ulong,ulong),(long,long)>();   // 이름(SHA-256)의 앞 128비트
            internal int Count{get{lock(map)return map.Count;}}
            internal long Total(){lock(map){long t=0;foreach(var v in map.Values)if(v.Length>0)t+=v.Length;return t;}}
            internal bool TryGet(string key,out (long Length,long Ticks) e){var k=Id(key);lock(map)return map.TryGetValue(k,out e);}
            internal void Set(string key,long length,long ticks){var k=Id(key);lock(map)map[k]=(length,ticks);}
            internal void Remove(string key){var k=Id(key);lock(map)map.Remove(k);}
            private static unsafe (ulong,ulong) Id(string key){fixed(char* p=key)return(Hex16(p),Hex16(p+16));}
            private static unsafe ulong Hex16(char* p){ulong v=0;for(int i=0;i<16;i++){int c=p[i];v=v<<4|(uint)(c<='9'?c-'0':c-'a'+10);}return v;}
            internal unsafe void Read(string root)
            {
                Root=root;FindData d;IntPtr h=FindFirstFileExW(Path.Combine(root,"*.sfc"),1,&d,0,IntPtr.Zero,2);   // 짧은 이름 빼고, 크게 묶어 읽기
                if(h==new IntPtr(-1)){int e=System.Runtime.InteropServices.Marshal.GetLastWin32Error();Ok=e==2||e==3;return;}   // 파일·폴더 없음 = 빈 캐시
                try
                {
                    lock(map)do
                    {
                        char* n=d.Name;int len=0;
                        while(len<69&&n[len]!=0){if(len<64&&!(n[len]>='0'&&n[len]<='9'||n[len]>='a'&&n[len]<='f'))break;len++;}
                        if(len!=68||n[64]!='.'||(d.Attr&16)!=0)continue;
                        map[(Hex16(n),Hex16(n+16))]=((long)d.SizeHigh<<32|d.SizeLow,DateTime.FromFileTimeUtc(d.Written).Ticks);
                    }while(FindNextFileW(h,&d)!=0);
                    Ok=true;
                }
                finally{FindClose(h);}
            }
        }
        private static FolderList folder;private static readonly object folderLock=new object();
        internal static FolderList Folder(string root)
        {
            lock(folderLock)
            {
                if(folder!=null&&string.Equals(folder.Root,root,StringComparison.Ordinal))return folder.Ok?folder:null;
                long t0=System.Diagnostics.Stopwatch.GetTimestamp();var f=new FolderList();try{f.Read(root);}catch{f.Root=root;f.Ok=false;}
                ListMs=(System.Diagnostics.Stopwatch.GetTimestamp()-t0)*1000.0/System.Diagnostics.Stopwatch.Frequency;ListFiles=f.Ok?f.Count:-1;folder=f;return f.Ok?f:null;
            }
        }
        private FolderList KnownFolder(){lock(folderLock)return folder!=null&&folder.Ok&&string.Equals(folder.Root,root,StringComparison.Ordinal)?folder:null;}
        private FolderList Listing()=>session==null||!UseList?null:Folder(root);
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential,Pack=4)] private unsafe struct FindData
        {internal uint Attr;internal long Created,Accessed,Written;internal uint SizeHigh,SizeLow,R0,R1;internal fixed char Name[260];internal fixed char Short[14];internal uint X0,X1,X2;}
        [System.Runtime.InteropServices.DllImport("kernel32",CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true,ExactSpelling=true)] private static extern unsafe IntPtr FindFirstFileExW(string name,int level,FindData* data,int op,IntPtr filter,int flags);
        [System.Runtime.InteropServices.DllImport("kernel32",ExactSpelling=true)] private static extern unsafe int FindNextFileW(IntPtr h,FindData* data);
        [System.Runtime.InteropServices.DllImport("kernel32",ExactSpelling=true)] private static extern int FindClose(IntPtr h);
        internal string Root=>root;
        // 맵을 여는 동안 이미 물은 파일의 수정 시각(없으면 false: 원래대로 묻는다)
        internal static bool TimeOf(string file,out DateTime t){var s=session;t=default;return s!=null&&file!=null&&s.Times.TryGetValue(file,out t);}
        // 파일의 신원(전체 경로·길이·수정 시각). 없는 파일이면 null
        internal static string IdentOf(string file){try{return Ident(file);}catch{return null;}}
        internal static string Key(string file,string variant)=>KeyOf(Ident(file),variant);
        internal static string KeyOf(string ident,string variant){using(var sha=SHA256.Create())return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(ident+variant)));}
        private static string Ident(string file)
        {
            var s=session;var memo=s?.Ident;string id;
            if(memo==null||!memo.TryGetValue(file,out id))
            {
                var info=new FileInfo(file);if(!info.Exists)throw new FileNotFoundException();
                id=info.FullName.ToUpperInvariant()+"\n"+info.Length+"\n"+info.LastWriteTimeUtc.Ticks+"\n";if(memo!=null){s.Times[file]=info.LastWriteTimeUtc;memo[file]=id;}
            }
            else System.Threading.Interlocked.Increment(ref IdentHits);
            return id;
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
        internal long Length(string key){if(!Valid(key))return -1;CacheWriter.Settle(key);var list=Listing();if(list!=null){if(!list.TryGet(key,out var e))return -1;if(e.Length>=0)return e.Length;}try{var f=new FileInfo(FilePath(key));return f.Exists?f.Length:-1;}catch{return -1;}}
        internal (long Length, long Ticks) Stamp(string key)
        {
            if (!Valid(key)) return default;
            CacheWriter.Settle(key);
            var list = Listing(); if (list != null) { if (!list.TryGet(key, out var e)) return default; if (e.Length >= 0) return e; }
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
            var list=Listing();if(list!=null&&!list.TryGet(key,out _)){System.Threading.Interlocked.Increment(ref ListMisses);return false;}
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
            catch(FileNotFoundException){list?.Remove(key);return false;}
            catch{return false;}
        }
        // TryRead 와 같은 검사(머리·키·검사합)를 네이티브로 하고, 내용은 스레드마다 다시 쓰는 버퍼에 둔다(관리 배열을 만들지 않음). data 는 다음 호출까지만 쓸 수 있다.
        internal unsafe bool TryReadNative(string key,ref byte* buffer,ref long capacity,out byte* data,out int length)
        {
            data=null;length=0;if(!Valid(key))return false;CacheWriter.Settle(key);
            var list=Listing();if(list!=null&&!list.TryGet(key,out _)){System.Threading.Interlocked.Increment(ref ListMisses);return false;}
            byte* k=stackalloc byte[64];for(int i=0;i<64;i++)k[i]=(byte)key[i];
            long n=SfNative.sf_cache_read(FilePath(key),k,ref buffer,ref capacity,Maximum);
            if(n<0){if(n==-2)list?.Remove(key);return false;}
            data=buffer+Header;length=(int)n;return true;
        }
        /// <summary>오래된 것부터 지워 limit 이하로 줄인다(0 = 모두). 이 캐시의 이름(16진수 64자리 .sfc)만 지운다. 파일마다 잠그므로 도중에 맵을 열어도 기다리지 않는다.</summary>
        internal long Trim(long limit,Func<bool> stop)
        {
            FileInfo[] files;try{files=new DirectoryInfo(root).GetFiles("*.sfc");}catch{return 0;}
            Array.Sort(files,(a,b)=>a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            long total=0,freed=0;foreach(var f in files)if(Valid(Path.GetFileNameWithoutExtension(f.Name)))total+=f.Length;
            foreach(var f in files)
            {
                if(total<=limit||stop())break;
                string name=Path.GetFileNameWithoutExtension(f.Name);if(!Valid(name))continue;
                lock(writer)try{long length=f.Length;f.Delete();total-=length;freed+=length;if(known>=0)known-=length;KnownFolder()?.Remove(name);}catch{}
            }
            return freed;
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
                        long length=f.Length;f.Delete();total-=length;KnownFolder()?.Remove(Path.GetFileNameWithoutExtension(f.Name));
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
                KnownFolder()?.Set(key,Header+(long)count,File.GetLastWriteTimeUtc(path).Ticks);
                return true;
            }
            catch{return false;}
            finally{if(temporary!=null)try{File.Delete(temporary);}catch{}}
        }
    }
}
