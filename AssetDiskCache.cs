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
            Store=null;if(!enabled)return;
            try
            {
                if(Codec.Length==0)using(var sha=SHA256.Create())using(var stream=typeof(AssetDiskCache).Assembly.GetManifestResourceStream("StutterFix.sfnative.dll"))
                    Codec=BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","");
                // 기본 위치는 내장 드라이브(LocalApplicationData). 모드 폴더는 USB SSD(D:)일 수 있어 읽기·쓰기가 느리다.
                if(string.IsNullOrWhiteSpace(directory))directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"StutterFix","asset-cache");
                long quota=Math.Max(64,Math.Min(4096,megabytes))*1048576L;
                // 남은 공간이 상한 + 4GB 보다 적으면 쓰지 않는다(드라이브가 꽉 차는 것을 막음).
                try
                {
                    var drive=new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory)));
                    if(drive.IsReady&&drive.AvailableFreeSpace<quota+(4L<<30)){Lg.I("[캐시] 남은 공간 부족("+(drive.AvailableFreeSpace>>20)+"MB): 디스크 캐시 쓰지 않음");return;}
                }catch{}
                Store=new PersistentBlobCache(directory,quota);
            }
            catch(Exception ex){try{Lg.I("[캐시] 사용할 수 없어 기존 방식: "+ex.Message);}catch{}}
        }
        internal static string ImageKey(string path,int side)=>PersistentBlobCache.Key(path,"dxt-v1/"+side+"/"+Codec);
        // VRAM 맞춤 압축(BC7, 원본 해상도). 압축기가 바뀌면(sfnative 해시) 키가 바뀐다. count 0 = 화질 미달이라 원본을 쓴다는 표시.
        internal static long Bc7Hits,Bc7Writes,Bc7RejectHits;
        internal static string Bc7Key(string path)=>PersistentBlobCache.Key(path,"bc7-v3/"+Codec);
        // 지난 열기에서 BC7 화질 미달로 표시된 그림인지(파일 크기만 본다: 표시는 머리 104 + 36바이트)
        internal static bool IsBc7Reject(string path){var s=Store;if(s==null)return false;try{long n=s.Length(Bc7Key(path));return n>0&&n<256;}catch{return false;}}
        // factor: 해상도를 고른 결과(1 = 원본, 0.5, 0.25), resChecked: 해상도 고르기를 해 본 결과인지(설정을 켰는데 안 해 본 결과면 다시 한다)
        // logicalW/H: 4의 배수로 채웠으면 원래 크기(0 이면 채우지 않음)
        internal static byte[] PackBc7(int w,int h,int format,float factor,bool resChecked,int logicalW,int logicalH,byte[] data)
        {
            using(var m=new MemoryStream())using(var b=new BinaryWriter(m))
            {b.Write(0x39434253);b.Write(w);b.Write(h);b.Write(format);b.Write(factor);b.Write(resChecked?1:0);b.Write(logicalW);b.Write(logicalH);int n=data==null?0:data.Length;b.Write(n);if(n>0)b.Write(data);return m.ToArray();}
        }
        internal static bool UnpackBc7(byte[] data,out int w,out int h,out int format,out float factor,out bool resChecked,out int logicalW,out int logicalH,out int offset,out int count)
        {
            w=h=format=offset=count=logicalW=logicalH=0;factor=1f;resChecked=false;
            try
            {
                using(var m=new MemoryStream(data,false))using(var b=new BinaryReader(m))
                {
                    int magic=b.ReadInt32();
                    if(magic!=0x37434253&&magic!=0x38434253&&magic!=0x39434253)return false;
                    w=b.ReadInt32();h=b.ReadInt32();format=b.ReadInt32();
                    if(magic!=0x37434253){factor=b.ReadSingle();resChecked=b.ReadInt32()!=0;if(!(factor>0f&&factor<=1f))return false;}
                    if(magic==0x39434253){logicalW=b.ReadInt32();logicalH=b.ReadInt32();if(logicalW<0||logicalH<0||logicalW>w||logicalH>h||(logicalW>0)!=(logicalH>0))return false;}
                    count=b.ReadInt32();
                    if(w<=0||h<=0||w>32768||h>32768||w%4!=0||h%4!=0)return false;
                    if(format!=PngDecoder.FormatRGBA32&&format!=PngDecoder.FormatARGB32&&format!=PngDecoder.FormatRGB24)return false;
                    if(count!=0&&count!=(long)(w/4)*(h/4)*16&&count!=(long)(w/4)*(h/4)*8)return false;   // BC7(16바이트/블록) 또는 BC1(8)
                    offset=(int)m.Position;return data.Length-offset==count;
                }
            }
            catch{return false;}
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
