using System;
using System.IO;
using System.Security.Cryptography;
using UnityEngine;

namespace StutterFix
{
    internal static class AssetDiskCache
    {
        internal static PersistentBlobCache Store;
        internal static string Codec="";
        internal static long DxtHits,DxtWrites,JsonHits,JsonWrites;
        internal static void Configure(bool enabled,int megabytes,string directory)
        {
            Store=null;Note="";
            // 기본 위치는 내장 드라이브(LocalApplicationData). 모드 폴더는 USB SSD(D:)일 수 있어 읽기·쓰기가 느리다.
            if(string.IsNullOrWhiteSpace(directory))directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"StutterFix","asset-cache");
            Root=directory;usedAt=-1;
            if(!enabled)return;
            try
            {
                if(Codec.Length==0)using(var stream=typeof(AssetDiskCache).Assembly.GetManifestResourceStream("StutterFix.sfnative.dll"))
                    Codec=NativeHash.Sha256(stream).ToUpperInvariant();   // 캐시 이름에 들어가므로 예전과 같은 대문자
                // 폴더를 못 만들거나 못 쓰면(권한, 백신, 끊긴 연결) 모든 조회가 조용히 '캐시 없음' 이 되어 맵을 열 때마다 새로 압축한다.
                // 그때는 모드 폴더에 두고, 그것도 안 되면 캐시 없이 돈다. 어느 쪽이든 로그에 남긴다.
                if(!Usable(directory,out string why))
                {
                    string other=Path.Combine(Main.Entry.Path,"asset-cache");
                    if(!Usable(other,out string why2)){Lg.I("[캐시] 폴더를 쓸 수 없음: "+directory+" ("+why+"), "+other+" ("+why2+"). 디스크 캐시 없이 돈다(맵을 열 때마다 이미지를 새로 압축)");Note=SettingsWindow.T("폴더를 쓸 수 없어 저장하지 않는 중","Not storing: the folder cannot be used");return;}
                    if(!told){told=true;Lg.I("[캐시] 폴더를 쓸 수 없어 모드 폴더로: "+directory+" ("+why+") -> "+other);}directory=Root=other;
                }
                long quota=Math.Max(64,Math.Min(16384,megabytes))*1048576L;
                // 드라이브의 10%(4~20GB)는 남긴다: 기본 위치가 윈도우 드라이브라, 4GB 만 남기면 거의 찬 PC 를 우리가 채워 버린다. 이미 쓰고 있는 캐시는 남은 공간에 더해 센다(예전에는 캐시가 클수록 '공간 부족'으로 꺼졌다).
                // 모자라면 상한을 줄이고, 0.5GB 도 안 되면 쓰지 않는다.
                try
                {
                    var drive=new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory)));
                    if(drive.IsReady)
                    {
                        long used=PersistentBlobCache.Folder(Path.GetFullPath(directory))?.Total()??0;   // 폴더 목록은 여기서 한 번 읽어 맵을 열 때도 쓴다(설정을 바꿀 때마다 2만 개를 다시 세던 것도 없앰)
                        long leave=Math.Max(4L<<30,Math.Min(20L<<30,drive.TotalSize/10));
                        long allowed=drive.AvailableFreeSpace+used-leave;
                        if(allowed<(512L<<20)){Lg.I("[캐시] 남은 공간 부족("+(drive.AvailableFreeSpace>>20)+"MB): 디스크 캐시 쓰지 않음");Note=SettingsWindow.T("디스크에 남은 공간이 적어 저장하지 않는 중","Not storing: little disk space left");return;}
                        if(allowed<quota){Lg.I("[캐시] 남은 공간에 맞춰 상한 "+(quota>>20)+" -> "+(allowed>>20)+"MB");quota=allowed;}
                    }
                }catch{}
                Store=new PersistentBlobCache(directory,quota);
                if((PersistentBlobCache.Folder(Store.Root)?.Total()??0)>quota)Trim(quota);   // 최대 크기를 줄였거나 디스크가 찼다
            }
            catch(Exception ex){try{Lg.I("[캐시] 사용할 수 없어 기존 방식: "+ex.Message);}catch{}}
        }
        private static bool told;internal static string Root="",Note="";internal static volatile bool Busy,Stopping;private static double usedAt=-1;private static long used;
        /// <summary>설정 창에 보일 사용량(바이트, 모르면 -1). 목록은 이미 메모리에 있고 1초에 한 번만 더한다.</summary>
        internal static long Used()
        {
            double now=Time.realtimeSinceStartupAsDouble;if(usedAt>=0&&now-usedAt<1)return used;usedAt=now;
            try{used=PersistentBlobCache.Folder(Path.GetFullPath(Root))?.Total()??-1;}catch{used=-1;}
            return used;
        }
        /// <summary>오래된 것부터 지워 limit 이하로(0 = 비우기). 파일 수천 개라 뒤 스레드에서.</summary>
        internal static void Trim(long limit)
        {
            if(Busy||Root.Length==0)return;Busy=true;
            var store=Store??new PersistentBlobCache(Root,1L<<30);
            new System.Threading.Thread(()=>
            {
                try{long freed=store.Trim(limit,()=>Stopping);Lg.I("[캐시] 이미지 저장 공간 정리: "+(freed>>20)+"MB 지움 (남길 크기 "+(limit>>20)+"MB)");}
                catch(Exception ex){Lg.I("[캐시] 정리 실패: "+ex.Message);}
                finally{Busy=false;}
            }){IsBackground=true,Name="StutterFix 캐시 정리",Priority=System.Threading.ThreadPriority.BelowNormal}.Start();
        }
        private static readonly System.Collections.Generic.Dictionary<string,string> usable=new System.Collections.Generic.Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);   // 폴더 -> 못 쓰는 까닭("" = 됨)
        /// <summary>실제로 만들고 쓰고 지워 본다. 설정을 바꿀 때마다 불리므로 폴더마다 실행 중 한 번만.</summary>
        private static bool Usable(string directory,out string why)
        {
            if(usable.TryGetValue(directory,out why))return why.Length==0;
            why="";
            try
            {
                Directory.CreateDirectory(directory);string probe=Path.Combine(directory,"write-test.tmp");
                File.WriteAllBytes(probe,new byte[]{1,2,3,4});bool same=File.ReadAllBytes(probe).Length==4;File.Delete(probe);
                if(!same)why="쓴 내용을 다시 못 읽음";
            }
            catch(Exception ex){why=ex.GetType().Name+": "+ex.Message;}
            usable[directory]=why;return why.Length==0;
        }
        internal static string ImageKey(string path,int side)=>PersistentBlobCache.Key(path,DxtVariant(side));
        internal static string DxtVariant(int side)=>"dxt-v1/"+side+"/"+Codec;
        // BC7 형식은 그대로 유효하므로 DLL 전체 해시와 분리한다. 전환 직전의 키를 유지해 통과 캐시도 그대로 읽는다.
        // DXT 키의 Codec 은 기존처럼 DLL 해시. BC7 미달만 아래 판 번호로 다시 시도한다.
        internal const string Bc7Codec="696E3608209708D2864DF974D4D26B505A0DC1D7F6879F75DDD261C30C6D7106";
        internal const int Bc7EncoderRevision=1;
        internal static long Bc7Hits,Bc7Writes,Bc7RejectHits;
        // 줄인 크기에서 압축한 결과(초대형 맵, ImagePrefetch.FitSide)는 크기를 키에 넣어 원본 크기 결과와 섞지 않는다.
        // 뒤에서 만드는 스레드는 대기열 항목의 크기를 ThreadSide(크기+1)로 쓴다.
        internal static int KeySide; [ThreadStatic] internal static int ThreadSide;
        internal static string Bc7Key(string path) => Bc7Key(path, ThreadSide > 0 ? ThreadSide - 1 : KeySide);
        internal static string Bc7Key(string path, int side) => PersistentBlobCache.Key(path, Bc7Variant(side));
        internal static string Bc7Variant(int side) => "bc7-v3/" + Bc7Codec + (side > 0 ? "/s" + side : "");
        // 판 번호를 길이에도 담아 계획 단계에서 본문을 읽지 않고 예전 미달 표시를 제외한다.
        internal const int RejectBlob=36+8*Bc7EncoderRevision, LowRejectBlob=RejectBlob+4;
        internal static bool HasBc7(string path)=>Bc7Length(path)>0;
        internal static bool IsBc7Reject(string path){long n=Bc7Length(path);return n==104+RejectBlob||n==104+LowRejectBlob;}
        internal static bool IsBc7RejectLow(string path)=>Bc7Length(path)==104+LowRejectBlob;
        internal static long UsableBc7Length(long n)=>n>0&&n<256&&n!=104+RejectBlob&&n!=104+LowRejectBlob?-1:n;
        internal static long Bc7Length(string path)
        {
            var memo = LenMemo; int side = ThreadSide > 0 ? ThreadSide - 1 : KeySide;
            if (memo != null && System.Threading.Thread.CurrentThread.ManagedThreadId == memoThread)
            {
                string k = side + "\n" + path;
                if (memo.TryGetValue(k, out long v))
                {
                    LenMemoHits++;
#if AUTOTEST
                    if (LenMemoVerify && Bc7LengthAt(path, side) != v) LenMemoDiff++;
#endif
                    return v;
                }
#if AUTOTEST
                if (++LenMemoMisses <= 6) Lg.I("[이미지] (시험) 캐시 길이 기억 빗나감: 쪽 " + side + ", " + path);
#endif
                v = Bc7LengthAt(path, side); memo[k] = v; return v;
            }
            return Bc7LengthAt(path, side);
        }
        internal static long Bc7LengthAt(string path, int side)
        {
            var store = Store;
            if (store == null) return -1;
            try { return UsableBc7Length(store.Length(Bc7Key(path, side))); }
            catch { return -1; }
        }
        // 맵 열기 계획(ImagePrefetch.Predict) 동안만: 이미지마다 같은 캐시 길이를 여러 번(미달 확인·쓸 수 있는지·계획) 묻는다.
        // 한 번에 파일 속성 조회 + SHA-256 키 + 캐시 파일 조회라 DD 이미지 수천 장에서 메인 스레드 0.2초 넘게 걸렸다.
        // 계획하는 메인 스레드만 쓰고, 끝나면 버린다. 작업 스레드가 미리 채워 둘 수 있다(MemoFill).
        internal static System.Collections.Concurrent.ConcurrentDictionary<string, long> LenMemo; private static int memoThread;
        internal static long LenMemoHits;
#if AUTOTEST
        internal static bool LenMemoVerify = false; internal static long LenMemoDiff; internal static long LenMemoMisses;   // 시험 빌드 대조(다름 0 확인됨). 켜 두면 시험 빌드의 열기 시간을 부풀려(DD 약 0.4초) 기본 끔, sfield 로 켬
#endif
        internal static void MemoBegin() { memoThread = System.Threading.Thread.CurrentThread.ManagedThreadId; LenMemo = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(); }
        internal static void MemoEnd() { LenMemo = null; }
        internal static void MemoFill(string path, int side) { var memo = LenMemo; if (memo != null) memo[side + "\n" + path] = Bc7LengthAt(path, side); }
        internal static byte[] PackBc7Reject(int w,int h,int format,bool low)
        {
            using(var m=new MemoryStream())using(var b=new BinaryWriter(m))
            {
                b.Write(0x3B434253);b.Write(w);b.Write(h);b.Write(format);b.Write(1f);b.Write(0);b.Write(0);b.Write(0);b.Write(0);
                b.Write(Bc7EncoderRevision);while(m.Length<RejectBlob)b.Write(0);if(low)b.Write(1);return m.ToArray();
            }
        }
        // factor: 해상도를 고른 결과(1 = 원본, 0.5, 0.25), resChecked: 해상도 고르기를 해 본 결과인지(설정을 켰는데 안 해 본 결과면 다시 한다)
        // logicalW/H: 4의 배수로 채웠으면 원래 크기(0 이면 채우지 않음)
        // 같은 블록이 연달아 나오면 줄여 쓴다(투명 바탕이 많아 Windflower 1,150MB -> 484MB, 12-11 하드디스크 캐시에서 두 번째 열기 14초를 기다렸다).
        // 앞머리 바이트 n: n<128 이면 서로 다른 블록 n+1 개가 이어지고, n>=128 이면 다음 블록 하나가 n-127 번 반복된다. 10% 넘게 줄 때만 쓴다.
        internal static byte[] PackBc7(int w,int h,int format,float factor,bool resChecked,int logicalW,int logicalH,byte[] data)
        {
            byte[] rle=null;int bs=data!=null&&data.Length==(w/4)*(h/4)*8?8:16;
            if(data!=null&&data.Length>0){rle=Rle(data,bs);if(rle.Length>data.Length*9L/10)rle=null;}
            using(var m=new MemoryStream())using(var b=new BinaryWriter(m))
            {
                // 줄이고 채운 그림(12-22)은 새 표시를 쓴다: 옛 판은 원래 크기를 채운 크기로 계산하므로 읽지 않고 다시 만들게 한다.
                bool both=factor<1f&&logicalW>0;
                b.Write(rle!=null?(both?0x3D434253:0x3A434253):(both?0x3C434253:0x39434253));b.Write(w);b.Write(h);b.Write(format);b.Write(factor);b.Write(resChecked?(ImagePrefetch.FitPad?2:1):0);b.Write(logicalW);b.Write(logicalH);int n=data==null?0:data.Length;b.Write(n);
                if(rle!=null){b.Write(rle.Length);b.Write(rle);}else if(n>0)b.Write(data);
                return m.ToArray();
            }
        }
        // PackBc7 과 바이트까지 같은 결과를 다시 쓰는 버퍼에(캐시 쓰기 스레드 전용). 돌려주는 값: 길이
        internal static unsafe int PackBc7Into(ref byte[] buf,int w,int h,int format,float factor,bool resChecked,int logicalW,int logicalH,byte* p,int n)
        {
            const int head=36;int bs=n==(w/4)*(h/4)*8?8:16,nb=n/bs;long limit=n*9L/10;
            if(buf==null||buf.Length<head+4+n+4096)buf=new byte[Math.Max(head+4+n+4096,1<<20)];
            int packed=0;bool rle=n>0;
            fixed(byte* b0=buf)
            {
                byte* o=b0+head+4;int i=0;
                while(rle&&i<nb)
                {
                    int r=1;byte* c=p+(long)i*bs;while(i+r<nb&&r<128&&Same(c,c+(long)r*bs,bs))r++;
                    if(r>=2){*o++=(byte)(127+r);Buffer.MemoryCopy(c,o,bs,bs);o+=bs;i+=r;}
                    else
                    {
                        int l=1;i++;
                        while(i<nb&&l<128&&!(i+1<nb&&Same(p+(long)i*bs,p+(long)(i+1)*bs,bs))){l++;i++;}
                        *o++=(byte)(l-1);Buffer.MemoryCopy(c,o,(long)l*bs,(long)l*bs);o+=(long)l*bs;
                    }
                    if(o-(b0+head+4)>limit)rle=false;   // 10% 넘게 줄지 않는다: 그대로 쓴다
                }
                packed=(int)(o-(b0+head+4));
                bool both=factor<1f&&logicalW>0;int* q=(int*)b0;
                q[0]=rle?(both?0x3D434253:0x3A434253):(both?0x3C434253:0x39434253);q[1]=w;q[2]=h;q[3]=format;*(float*)(q+4)=factor;q[5]=resChecked?(ImagePrefetch.FitPad?2:1):0;q[6]=logicalW;q[7]=logicalH;q[8]=n;
                if(rle){q[9]=packed;return head+4+packed;}
                Buffer.MemoryCopy(p,b0+head,n,n);return head+n;
            }
        }
        private static unsafe byte[] Rle(byte[] d,int bs)
        {
            var o=new MemoryStream(d.Length/2);int nb=d.Length/bs,i=0;
            fixed(byte* p=d)
            {
                while(i<nb)
                {
                    int r=1;while(i+r<nb&&r<128&&Same(p+i*bs,p+(i+r)*bs,bs))r++;
                    if(r>=2){o.WriteByte((byte)(127+r));o.Write(d,i*bs,bs);i+=r;continue;}
                    int s=i,l=1;i++;
                    while(i<nb&&l<128&&!(i+1<nb&&Same(p+i*bs,p+(i+1)*bs,bs))){l++;i++;}
                    o.WriteByte((byte)(l-1));o.Write(d,s*bs,l*bs);
                }
            }
            return o.ToArray();
        }
        private static unsafe bool Same(byte* a,byte* b,int bs){ulong* x=(ulong*)a,y=(ulong*)b;return x[0]==y[0]&&(bs==8||x[1]==y[1]);}
        // 줄여 쓴 블록을 풀어 dst 에(count 바이트). 모자라거나 남으면 false
        // Mono 의 Buffer.MemoryCopy 는 16바이트를 옮길 때도 관리 코드로 1~4바이트씩 옮겨, PLUM 다시 열기에서 작업 스레드 CPU 의 절반이 여기였다(12-23).
        internal static unsafe bool UnRle(byte[] src,int off,int len,IntPtr dst,int count,int bs){if(off<0||len<0||off+len>src.Length)return false;fixed(byte* s0=src)return UnRle(s0+off,len,(byte*)dst,count,bs);}
        internal static unsafe bool UnRle(byte* s,int len,byte* d,int count,int bs)
        {
            if(SfNative.CanBlob)return SfNative.sf_unrle(s,len,d,count,bs)!=0;
            int o=0;byte* e=s+len;
            while(s<e)
            {
                int n=*s++;
                if(n>=128){int r=n-127;if(s+bs>e||o+r*bs>count)return false;for(int k=0;k<r;k++){Buffer.MemoryCopy(s,d+o,bs,bs);o+=bs;}s+=bs;}
                else{int l=(n+1)*bs;if(s+l>e||o+l>count)return false;Buffer.MemoryCopy(s,d+o,l,l);o+=l;s+=l;}
            }
            return o==count;
        }
        // 해상도 고르기 판: 0 = 안 해 봄, 1 = 줄인 크기가 4의 배수일 때만 해 봄(12-21 까지), 2 = 채우기까지 쳐서 모두 해 봄
        internal static int ResLevel(byte[] blob)=>blob!=null&&blob.Length>=24&&BitConverter.ToInt32(blob,0)!=0x37434253?BitConverter.ToInt32(blob,20):0;
        internal static unsafe int ResLevel(byte* p,int len)=>len>=24&&*(int*)p!=0x37434253?*(int*)(p+20):0;
        internal static void SetResLevel(byte[] blob,int level){Buffer.BlockCopy(BitConverter.GetBytes(level),0,blob,20,4);}
        internal static unsafe bool UnpackBc7(byte[] data,out int w,out int h,out int format,out float factor,out bool resChecked,out int logicalW,out int logicalH,out int offset,out int count,out int packed)
        {
            if(data==null){w=h=format=offset=count=logicalW=logicalH=packed=0;factor=1f;resChecked=false;return false;}
            fixed(byte* p=data)return UnpackBc7(p,data.Length,out w,out h,out format,out factor,out resChecked,out logicalW,out logicalH,out offset,out count,out packed);
        }
        internal static unsafe bool UnpackBc7(byte* p,int len,out int w,out int h,out int format,out float factor,out bool resChecked,out int logicalW,out int logicalH,out int offset,out int count,out int packed)
        {
            w=h=format=offset=count=logicalW=logicalH=packed=0;factor=1f;resChecked=false;
            if(p==null||len<4)return false;
            int magic=*(int*)p;
            if(magic==0x3C434253)magic=0x39434253;else if(magic==0x3D434253)magic=0x3A434253;
            if(magic!=0x37434253&&magic!=0x38434253&&magic!=0x39434253&&magic!=0x3A434253&&magic!=0x3B434253)return false;
            int at=4,head=16+(magic!=0x37434253?8:0)+(magic>=0x39434253?8:0);if(len<4+head)return false;   // 가로·세로·형식(+배율·표시)(+채우기 전 크기)+길이
            w=*(int*)(p+at);h=*(int*)(p+at+4);format=*(int*)(p+at+8);at+=12;
            if(magic!=0x37434253){factor=*(float*)(p+at);resChecked=*(int*)(p+at+4)!=0;at+=8;if(!(factor>0f&&factor<=1f))return false;}
            if(magic>=0x39434253){logicalW=*(int*)(p+at);logicalH=*(int*)(p+at+4);at+=8;if(logicalW<0||logicalH<0||logicalW>w||logicalH>h||(logicalW>0)!=(logicalH>0))return false;}
            count=*(int*)(p+at);at+=4;
            if(w<=0||h<=0||w>32768||h>32768||w%4!=0||h%4!=0)return false;
            if(format!=PngDecoder.FormatRGBA32&&format!=PngDecoder.FormatARGB32&&format!=PngDecoder.FormatRGB24)return false;
            if(count!=0&&count!=(long)(w/4)*(h/4)*16&&count!=(long)(w/4)*(h/4)*8)return false;   // BC7(16바이트/블록) 또는 BC1(8)
            if(count==0)
            {
                if(magic!=0x3B434253||len<at+4||*(int*)(p+at)!=Bc7EncoderRevision||(len!=RejectBlob&&len!=LowRejectBlob))return false;
                offset=len;return len!=LowRejectBlob||*(int*)(p+len-4)==1;
            }
            if(magic==0x3B434253)return false;
            if(magic==0x3A434253){if(len<at+4)return false;packed=*(int*)(p+at);at+=4;offset=at;return packed>0&&len-offset==packed;}   // 줄여 쓴 블록(UnRle 로 푼다)
            offset=at;return len-offset==count;
        }
        internal static byte[] PackDxt(int w,int h,int format,float factor,bool dxt5,byte[] data)
        {
            using(var m=new MemoryStream())using(var b=new BinaryWriter(m))
            {b.Write(w);b.Write(h);b.Write(format);b.Write(factor);b.Write(dxt5);b.Write(data.Length);b.Write(data);return m.ToArray();}
        }
        internal static bool UnpackDxt(byte[] data,out int w,out int h,out int format,out float factor,out bool dxt5,out byte[] blocks,out int offset)
        {
            w=h=format=0;factor=1;dxt5=false;blocks=null;offset=0;
            try
            {
                using(var m=new MemoryStream(data,false))using(var b=new BinaryReader(m))
                {
                    w=b.ReadInt32();h=b.ReadInt32();format=b.ReadInt32();factor=b.ReadSingle();dxt5=b.ReadBoolean();int count=b.ReadInt32();
                    if(w<=0||h<=0||w>32768||h>32768||w%4!=0||h%4!=0||!(factor>0&&factor<=1)||count<=0||count!=m.Length-m.Position)return false;
                    if(format!=PngDecoder.FormatRGBA32&&format!=PngDecoder.FormatARGB32&&format!=PngDecoder.FormatRGB24)return false;
                    if(dxt5!=(format!=PngDecoder.FormatRGB24)||count!=(long)(w/4)*(h/4)*(dxt5?16:8))return false;
                    blocks=data;offset=(int)m.Position;return data.Length-offset==count;   // 블록은 복사하지 않고 읽은 덩어리 안의 위치로 가리킨다
                }
            }
            catch{return false;}
        }
    }
}
