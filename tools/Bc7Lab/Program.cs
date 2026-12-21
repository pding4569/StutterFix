#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

unsafe class Native
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate long Encoder(byte* s,int w,int h,int layout,byte* d,int y0,int y1);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate long EncoderEx(byte* s,int w,int h,int layout,byte* d,int y0,int y1,int candidates);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void Decoder(byte* s,int w,int h,byte* d);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int Psnr(byte* s,int w,int h,int layout,byte* d);
    public Encoder Encode,Reference; public EncoderEx Ex,ExC; public Decoder Decode; public Psnr Quality;
    public List<(string Name,EncoderEx Encode)> Targets=new();
    public Native(string path,bool old=false)
    {
        nint dll=NativeLibrary.Load(Path.GetFullPath(path));
        T Load<T>(string n) where T:Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(dll,n));
        Encode=Load<Encoder>("sf_bc7_encode_rows3");Reference=Load<Encoder>("sf_bc7_encode_rows2_c");
        Decode=Load<Decoder>("sf_bc7_decode");Quality=Load<Psnr>("sf_bc7_psnr100");
        Ex=old?null!:Load<EncoderEx>("sf_bc7_encode_rows_ex");ExC=old?null!:Load<EncoderEx>("sf_bc7_encode_rows_ex_c");
        if(!old)foreach(string target in new[]{"sse2","sse4","avx2"})Targets.Add((target,Load<EncoderEx>("sf_bc7_encode_rows_ex_"+target)));
        if(!old&&Environment.GetEnvironmentVariable("BC7_GATE") is string g&&NativeLibrary.TryGetExport(dll,"sf_bc7_set_partition_gate",out nint sp))
            ((delegate* unmanaged[Cdecl]<int,void>)sp)(int.Parse(g));
    }
    public byte[] Unpack(byte[] blocks,int w,int h)
    {
        var d=new byte[w*h*4];fixed(byte* b=blocks)fixed(byte* p=d)Decode(b,w,h,p);return d;
    }
}
static unsafe class Gpu
{
    [DllImport("bc7lab_gpu",CallingConvention=CallingConvention.Cdecl)] public static extern int bc7lab_init(int warp);
    [DllImport("bc7lab_gpu",CallingConvention=CallingConvention.Cdecl)] static extern nint bc7lab_adapter();
    [DllImport("bc7lab_gpu",CallingConvention=CallingConvention.Cdecl)] static extern int bc7lab_gpu(byte* src,int w,int h,int control,byte* expected,out long different,out int maxDelta);
    [DllImport("bc7lab_gpu",CallingConvention=CallingConvention.Cdecl,CharSet=CharSet.Unicode)] static extern int bc7lab_png(string file,out int w,out int h,byte* rgba,int capacity);
    public static string Adapter=>Marshal.PtrToStringUTF8(bc7lab_adapter())!;
    public static void CheckHr(int hr) {if(hr<0)Marshal.ThrowExceptionForHR(hr);}
    public static (long Different,int Max) Compare(byte[] src,int w,int h,byte[] expected,bool control=false)
    {
        fixed(byte* s=src)fixed(byte* e=expected){CheckHr(bc7lab_gpu(s,w,h,control?1:0,e,out long n,out int m));return(n,m);}
    }
    public static (byte[] Rgba,int W,int H) Png(string file)
    {
        CheckHr(bc7lab_png(file,out int w,out int h,null,0));var b=new byte[checked(w*h*4)];
        fixed(byte* p=b)CheckHr(bc7lab_png(file,out w,out h,p,b.Length));return(b,w,h);
    }
}
unsafe class Program
{
    // Separate specification data in the oracle. The GPU's built-in tables independently check these.
    static readonly int[] Masks={0xCCCC,0x8888,0xEEEE,0xECC8,0xC880,0xFEEC,0xFEC8,0xEC80,0xC800,0xFFEC,0xFE80,0xE800,0xFFE8,0xFF00,0xFFF0,0xF000,0xF710,0x008E,0x7100,0x08CE,0x008C,0x7310,0x3100,0x8CCE,0x088C,0x3110,0x6666,0x366C,0x17E8,0x0FF0,0x718E,0x399C,0xAAAA,0xF0F0,0x5A5A,0x33CC,0x3C3C,0x55AA,0x9696,0xA55A,0x73CE,0x13C8,0x324C,0x3BDC,0x6996,0xC33C,0x9966,0x0660,0x0272,0x04E4,0x4E40,0x2720,0xC936,0x936C,0x39C6,0x639C,0x9336,0x9CC6,0x817E,0xE718,0xCCF0,0x0FCC,0x7744,0xEE22};
    static readonly int[] Anchors={15,15,15,15,15,15,15,15,15,15,15,15,15,15,15,15,15,2,8,2,2,8,8,15,2,8,2,2,8,8,2,2,15,15,6,8,2,8,15,15,2,8,2,2,2,15,15,6,6,2,6,8,15,15,2,2,15,15,15,15,15,2,2,15};
    static readonly int[] W2={0,21,43,64},W3={0,9,18,27,37,46,55,64};
    static readonly JsonSerializerOptions Json=new(){WriteIndented=true};
    static void Require(bool b,string why){if(!b)throw new InvalidOperationException(why);}
    static void Save(string path,object obj)=>File.WriteAllText(path,JsonSerializer.Serialize(obj,Json),new UTF8Encoding(false));
    static int Mode(byte b){for(int m=0;m<8;m++)if((b&(1<<m))!=0)return m;return 8;}
    static long[] Modes(byte[] blocks){var m=new long[9];for(int i=0;i<blocks.Length;i+=16)m[Mode(blocks[i])]++;return m;}
    static long Encode(Native n,byte[] s,int w,int h,int layout,byte[] b,int candidates,bool reference=false)
    {fixed(byte* p=s)fixed(byte* d=b)return reference?n.ExC(p,w,h,layout,d,0,(h+3)/4,candidates):n.Ex(p,w,h,layout,d,0,(h+3)/4,candidates);}
    static long Se(byte[] s,byte[] d)
    {
        long se=0;for(int i=0;i<s.Length;i+=4){for(int c=0;c<3;c++){long v=s[i+c]*s[i+3]-d[i+c]*d[i+3];se+=v*v;}long a=s[i+3]-d[i+3];se+=a*a*65025;}return se;
    }
    static long Visible(byte[] s){long n=0;for(int i=3;i<s.Length;i+=4)if(s[i]!=0)n++;return n;}
    static double Db(long se,long pixels)=>se==0?99:10*Math.Log10(65025.0*65025.0*Math.Max(1,pixels)*4/se);
    static byte[] Layout(byte[] s,int lay)
    {
        if(lay==0)return s;var r=new byte[s.Length/4*(lay==2?3:4)];
        for(int i=0;i<s.Length/4;i++)if(lay==1){r[i*4]=s[i*4+3];for(int c=0;c<3;c++)r[i*4+1+c]=s[i*4+c];}
        else for(int c=0;c<3;c++)r[i*3+c]=s[i*4+c];return r;
    }
    static byte[] Fixture(int w,int h)
    {
        var random=new Random(20261221);var rgba=new byte[w*h*4];
        for(int by=0;by<(h+3)/4;by++)for(int bx=0;bx<(w+3)/4;bx++) {
            int kind=(by*((w+3)/4)+bx)%8,part=(bx+by*7)%64;var ep=new byte[4,4];
            for(int e=0;e<4;e++)for(int c=0;c<4;c++)ep[e,c]=(byte)random.Next(256);
            for(int y=0;y<4;y++)for(int x=0;x<4;x++) {
                int sx=bx*4+x,sy=by*4+y;if(sx>=w||sy>=h)continue;
                int i=(sy*w+sx)*4,subset=(Masks[part]>>(y*4+x))&1;
                for(int c=0;c<4;c++)rgba[i+c]=kind switch {
                    0=>ep[0,c],1=>(byte)random.Next(256),2=>ep[subset*2,c],
                    3 or 4=>(byte)((ep[subset*2,c]*(3-x)+ep[subset*2+1,c]*x+1)/3),
                    5=>(byte)(x*60+y*5),6=>(byte)0,_=>ep[0,c]};
                if(kind==2||kind==3||kind==5)rgba[i+3]=255;
            }
        }
        return rgba;
    }
    static void Synthetic(Native n,string output)
    {
        const int count=64*(4+16+16)*16,w=512;int h=count/128*4;
        var blocks=new byte[count*16];var oracle=new byte[w*h*4];var rng=new Random(731);
        int b=0;
        foreach(int mode in new[]{1,3,7})for(int part=0;part<64;part++)for(int ps=0;ps<(mode==1?4:16);ps++)for(int variant=0;variant<16;variant++) {
            int nc=mode==7?4:3,eb=mode==1?6:mode==3?7:5,ib=mode==1?3:2,mx=(1<<eb)-1;
            var q=new int[4,4];var pb=new int[4];var ix=new int[16];
            for(int e=0;e<4;e++){pb[e]=(ps>>(mode==1?e/2:e))&1;for(int c=0;c<nc;c++)q[e,c]=variant<4?((e+c+variant)%2==0?0:mx):rng.Next(mx+1);}
            for(int i=0;i<16;i++){ix[i]=variant switch{0=>0,1=>(1<<ib)-1,2=>i% (1<<ib),3=>((i&1)==0?0:(1<<ib)-1),_=>rng.Next(1<<ib)};if(i==0||i==Anchors[part])ix[i]&=(1<<(ib-1))-1;}
            int bit=0;
            void Put(int value,int bits){for(int k=0;k<bits;k++,bit++)if(((value>>k)&1)!=0)blocks[b*16+bit/8]|=(byte)(1<<(bit%8));}
            Put(1<<mode,mode+1);Put(part,6);
            for(int c=0;c<nc;c++)for(int e=0;e<4;e++)Put(q[e,c],eb);
            if(mode==1){Put(pb[0],1);Put(pb[2],1);}else for(int e=0;e<4;e++)Put(pb[e],1);
            for(int i=0;i<16;i++)Put(ix[i],ib-((i==0||i==Anchors[part])?1:0));Require(bit==128,"Synthetic bit count");
            for(int i=0;i<16;i++) {
                int e=((Masks[part]>>i)&1)*2,weight=(ib==3?W3:W2)[ix[i]],dst=(((b/128)*4+i/4)*w+(b%128)*4+i%4)*4;
                for(int c=0;c<nc;c++){int a=(q[e,c]<<1)|pb[e],z=(q[e+1,c]<<1)|pb[e+1];int precision=eb+1;a=(a<<(8-precision))|((a<<(8-precision))>>precision);z=(z<<(8-precision))|((z<<(8-precision))>>precision);oracle[dst+c]=(byte)(((64-weight)*a+weight*z+32)>>6);}
                if(nc==3)oracle[dst+3]=255;
            }
            b++;
        }
        byte[] cpu=n.Unpack(blocks,w,h);long cpuBad=cpu.Where((v,i)=>v!=oracle[i]).LongCount();
        var runs=new List<object>();
        foreach(int warp in new[]{0,1}) {
            Gpu.CheckHr(Gpu.bc7lab_init(warp));var compare=Gpu.Compare(blocks,w,h,cpu);var control=Gpu.Compare(oracle,w,h,oracle,true);
            runs.Add(new{WarpRequested=warp,Adapter=Gpu.Adapter,Blocks=count,DifferentBytes=compare.Different,MaxDelta=compare.Max,ControlDifferent=control.Different});
            Require(compare.Different==0&&control.Different==0,"GPU synthetic mismatch");
        }
        Save(Path.Combine(output,"synthetic-gpu.json"),new{Blocks=count,CpuOracleDifferent=cpuBad,Modes=Modes(blocks),Runs=runs});Require(cpuBad==0,"CPU oracle mismatch");
    }
    static void Selftest(Native n,Native old,string output)
    {
        var orientation=new byte[3*2*4];
        for(int i=0;i<6;i++){orientation[i*4]=(byte)(i<3?10+i:17+i);orientation[i*4+3]=255;}
        var ordered=Pad(orientation,3,2,out int paddedW,out int paddedH);
        int[] expectedRed={20,21,22,22,10,11,12,12,10,11,12,12,10,11,12,12};
        Require(paddedW==4&&paddedH==4,"Unity input dimensions");
        for(int i=0;i<16;i++)Require(ordered[i*4]==expectedRed[i]&&ordered[i*4+1]==0&&ordered[i*4+2]==0&&ordered[i*4+3]==255,"Unity bottom-up input/edge padding");
        Save(Path.Combine(output,"input-layout-selftest.json"),new{Passed=true,Layout=0,Rows="bottom-up, matching PngDecoder",Padding="repeat last stored row and column"});
        var results=new List<object>();
        foreach(var (w,h) in new[]{(128,128),(137,71),(2048,4),(4,4)})foreach(int lay in new[]{0,1,2}) {
            byte[] source=Fixture(w,h),rgba=source.ToArray();if(lay==2)for(int i=3;i<rgba.Length;i+=4)rgba[i]=255;
            byte[] input=Layout(source,lay),blocks=new byte[((w+3)/4)*((h+3)/4)*16],c=new byte[blocks.Length],before=new byte[blocks.Length];
            fixed(byte* p=input)fixed(byte* d=before)old.Encode(p,w,h,lay,d,0,(h+3)/4);
            foreach(int k in new[]{0,1,4,8}) {
                long se=Encode(n,input,w,h,lay,blocks,k),ce=Encode(n,input,w,h,lay,c,k,true);
                int different=blocks.Where((v,i)=>v!=c[i]).Count();Require(different==0&&se==ce,$"C/ISPC mismatch {w}x{h} layout {lay} k{k} bytes {different} se {se}/{ce}");
                foreach(var target in n.Targets) {
                    if(target.Name=="avx2"&&!System.Runtime.Intrinsics.X86.Avx2.IsSupported)continue;
                    if(target.Name=="sse4"&&!System.Runtime.Intrinsics.X86.Sse41.IsSupported)continue;
                    long te;fixed(byte* p=input)fixed(byte* d=c)te=target.Encode(p,w,h,lay,d,0,(h+3)/4,k);
                    Require(te==se&&blocks.AsSpan().SequenceEqual(c),"ISA mismatch "+target.Name);
                }
                if(k==0) {
                    long pe,re;fixed(byte* p=input)fixed(byte* d=c)pe=n.Encode(p,w,h,lay,d,0,(h+3)/4);
                    Require(pe==se&&blocks.AsSpan().SequenceEqual(c),"Product ISPC entry mismatch");
                    fixed(byte* p=input)fixed(byte* d=c)re=n.Reference(p,w,h,lay,d,0,(h+3)/4);
                    Require(re==se&&blocks.AsSpan().SequenceEqual(c),"Product C entry mismatch");
                    int half=((h+3)/4)/2;
                    fixed(byte* p=input)fixed(byte* d=c){pe=n.Ex(p,w,h,lay,d,0,half,k)+n.Ex(p,w,h,lay,d,half,(h+3)/4,k);}
                    Require(pe==se&&blocks.AsSpan().SequenceEqual(c),"Row slicing mismatch");
                }
                if(k==0)Require(blocks.AsSpan().SequenceEqual(before),"Original DLL differs from k=0 baseline");
                byte[] dec=n.Unpack(blocks,w,h);long actual=Se(rgba,dec);
                if(w%4==0&&h%4==0)Require(se==actual,$"Returned error mismatch {se}/{actual}");
                int ps;fixed(byte* s=input)fixed(byte* d=blocks)ps=n.Quality(s,w,h,lay,d);
                Require(Math.Abs(ps-(int)(Db(actual,(long)w*h)*100))<=1,"PSNR decoder mismatch");
                results.Add(new{W=w,H=h,Layout=lay,Candidates=k,Blocks=blocks.Length/16,DifferentBytes=different,Error=se,DecodedError=actual,Psnr100=ps,Modes=Modes(blocks)});
            }
        }
        Save(Path.Combine(output,"encoder-selftest.json"),results);Synthetic(n,output);CacheChecks.Run(output);
        Console.WriteLine("Selftest passed: C/ISPC, original baseline, layouts, padding, PSNR, hardware and WARP.");
    }
    static (long RawWorse,long VisibleWorse,long Changed) BlockCompare(byte[] rgba,byte[] a,byte[] b,int w,int h)
    {
        long rawBad=0,visBad=0,changed=0;
        for(int by=0;by<h;by+=4)for(int bx=0;bx<w;bx+=4) {
            long ra=0,rb=0,va=0,vb=0;bool diff=false;
            for(int y=by;y<Math.Min(h,by+4);y++)for(int x=bx;x<Math.Min(w,bx+4);x++) {
                int i=(y*w+x)*4;
                for(int c=0;c<4;c++){long da=rgba[i+c]-a[i+c],db=rgba[i+c]-b[i+c];ra+=da*da;rb+=db*db;diff|=a[i+c]!=b[i+c];}
                for(int c=0;c<3;c++){long da=rgba[i+c]*rgba[i+3]-a[i+c]*a[i+3],db=rgba[i+c]*rgba[i+3]-b[i+c]*b[i+3];va+=da*da;vb+=db*db;}
                long aa=rgba[i+3]-a[i+3],ab=rgba[i+3]-b[i+3];va+=aa*aa*65025;vb+=ab*ab*65025;
            }
            if(rb>ra)rawBad++;if(vb>va)visBad++;if(diff)changed++;
        }
        return(rawBad,visBad,changed);
    }
    static byte[] Pad(byte[] src,int w,int h,out int pw,out int ph)
    {
        // WIC is top-down. PngDecoder writes Unity's bottom row first; flip before edge padding.
        int stride=w*4;var row=new byte[stride];
        for(int y=0;y<h/2;y++){int a=y*stride,b=(h-1-y)*stride;Buffer.BlockCopy(src,a,row,0,stride);Buffer.BlockCopy(src,b,src,a,stride);Buffer.BlockCopy(row,0,src,b,stride);}
        pw=(w+3)/4*4;ph=(h+3)/4*4;if(pw==w&&ph==h)return src;
        var dst=new byte[pw*ph*4];for(int y=0;y<ph;y++){int sy=Math.Min(y,h-1);Buffer.BlockCopy(src,sy*stride,dst,y*pw*4,stride);for(int x=w;x<pw;x++)for(int c=0;c<4;c++)dst[(y*pw+x)*4+c]=src[(sy*w+w-1)*4+c];}return dst;
    }
    record Row(string Map,string File,int W,int H,int PaddedW,int PaddedH,long VisiblePixels,double OldDb,double NewDb,double OldAllDb,double NewAllDb,double OldSeconds,double NewSeconds,long Blocks,long RawWorse,long VisibleWorse,long Changed,long GpuDifferent,long ControlDifferent,long ReferenceDifferent,long[] Modes);
    static bool PngHeader(string path,out int w,out int h)
    {
        w=h=0;using var s=File.OpenRead(path);Span<byte>d=stackalloc byte[24];if(s.Read(d)!=24||!d[..8].SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))return false;
        w=System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(d[16..20]);h=System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(d[20..24]);return w>0&&h>0;
    }
    static void Benchmark(Native n,Native old,string output,int candidates,int max,IEnumerable<string> roots)
    {
        Gpu.CheckHr(Gpu.bc7lab_init(0));string adapter=Gpu.Adapter;
        string detail=Path.Combine(output,"images.jsonl");var rows=new List<Row>();var failures=new List<object>();var excluded=new List<object>();
        if(File.Exists(detail))foreach(string line in File.ReadLines(detail))rows.Add(JsonSerializer.Deserialize<Row>(line)!);
        var done=rows.Select(x=>x.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var writer=new StreamWriter(detail,append:true,new UTF8Encoding(false)){AutoFlush=true};
        var warm=Fixture(128,128);var wb=new byte[warm.Length/4];Encode(n,warm,128,128,0,wb,candidates);fixed(byte* p=warm)fixed(byte* d=wb)old.Encode(p,128,128,0,d,0,32);
        int processed=0;
        foreach(string root in roots) {
        var eligible=new List<string>();
        foreach(string file in Directory.EnumerateFiles(root,"*.png",SearchOption.AllDirectories).OrderBy(x=>x,StringComparer.OrdinalIgnoreCase)) {
            if(!PngHeader(file,out int ew,out int eh)){excluded.Add(new{File=file,Reason="Not a PNG signature"});continue;}
            if((long)ew*eh<1048576){excluded.Add(new{File=file,Reason="Below 1024*1024 pixels"});continue;}
            eligible.Add(file);
        }
        IEnumerable<string> selected=eligible;
        if(max>0&&eligible.Count>max)selected=Enumerable.Range(0,max).Select(i=>eligible[(int)((long)i*(eligible.Count-1)/Math.Max(1,max-1))]);
        foreach(string file in selected) {
            if(done.Contains(file))continue;
            if(!PngHeader(file,out int ow,out int oh)){excluded.Add(new{File=file,Reason="Not a PNG signature"});continue;}
            if((long)ow*oh<1048576){excluded.Add(new{File=file,Reason="Below 1024*1024 pixels"});continue;}
            try {
                var loaded=Gpu.Png(file);Require(loaded.W==ow&&loaded.H==oh,"WIC dimensions");byte[] rgba=Pad(loaded.Rgba,ow,oh,out int w,out int h);
                var before=new byte[w*h];var after=new byte[before.Length];double ot,nt;long se;
                // Alternate order to reduce systematic cache/thermal bias. Encoding is single-threaded.
                fixed(byte* p=rgba)fixed(byte* b=before)fixed(byte* a=after) {
                    var timer=new Stopwatch();
                    if((processed&1)==0){timer.Start();old.Encode(p,w,h,0,b,0,h/4);timer.Stop();ot=timer.Elapsed.TotalSeconds;timer.Restart();se=n.Ex(p,w,h,0,a,0,h/4,candidates);timer.Stop();nt=timer.Elapsed.TotalSeconds;}
                    else{timer.Start();se=n.Ex(p,w,h,0,a,0,h/4,candidates);timer.Stop();nt=timer.Elapsed.TotalSeconds;timer.Restart();old.Encode(p,w,h,0,b,0,h/4);timer.Stop();ot=timer.Elapsed.TotalSeconds;}
                }
                byte[] od=n.Unpack(before,w,h),nd=n.Unpack(after,w,h);long os=Se(rgba,od),ns=Se(rgba,nd);Require(ns==se,"Image returned error differs from decoded error");
                long visible=Visible(rgba);var compare=BlockCompare(rgba,od,nd,w,h);
                var gpu=Gpu.Compare(after,w,h,nd);var control=processed==0?Gpu.Compare(rgba,w,h,rgba,true):(0L,0);
                // Each file: one deterministic row against C, exercising actual image blocks and lane divergence.
                int row=(processed*17)%(h/4);var cr=new byte[after.Length];long crse;
                fixed(byte* p=rgba)fixed(byte* d=cr)crse=n.ExC(p,w,h,0,d,row,row+1,candidates);
                long refbad=0;for(int i=row*(w/4)*16;i<(row+1)*(w/4)*16;i++)if(cr[i]!=after[i])refbad++;
                Require(compare.RawWorse==0&&compare.VisibleWorse==0&&gpu.Different==0&&control.Item1==0&&refbad==0,"Image quality/parity regression");
                var record=new Row(Path.GetFileName(root.TrimEnd('/','\\')),file,ow,oh,w,h,visible,Db(os,visible),Db(ns,visible),Db(os,(long)w*h),Db(ns,(long)w*h),ot,nt,after.Length/16,compare.RawWorse,compare.VisibleWorse,compare.Changed,gpu.Different,control.Item1,refbad,Modes(after));
                rows.Add(record);writer.WriteLine(JsonSerializer.Serialize(record));processed++;
                Console.WriteLine($"{rows.Count}: {record.Map}/{Path.GetFileName(file)} {ow}x{oh}: {record.OldDb:F3}->{record.NewDb:F3}dB; {ot:F3}->{nt:F3}s");
                if(processed%10==0)Summary();
            } catch(Exception ex){failures.Add(new{File=file,Error=ex.ToString()});Save(Path.Combine(output,"failures.json"),failures);throw;}
        }}
        Summary();Save(Path.Combine(output,"excluded.json"),excluded);
        void Summary() {
            Save(Path.Combine(output,"summary.json"),new{Candidates=candidates,Adapter=adapter,EncodingThreads=1,Images=rows.Count,Maps=rows.GroupBy(x=>x.Map).Select(g=>new{
                Map=g.Key,Images=g.Count(),Pixels=g.Sum(x=>(long)x.W*x.H),Blocks=g.Sum(x=>x.Blocks),
                Old45=g.Count(x=>x.OldDb>=45),New45=g.Count(x=>x.NewDb>=45),Old40=g.Count(x=>x.OldDb>=40),New40=g.Count(x=>x.NewDb>=40),Old35=g.Count(x=>x.OldDb>=35),New35=g.Count(x=>x.NewDb>=35),
                OldAll45=g.Count(x=>x.OldAllDb>=45),NewAll45=g.Count(x=>x.NewAllDb>=45),
                OldSeconds=g.Sum(x=>x.OldSeconds),NewSeconds=g.Sum(x=>x.NewSeconds),TimeRatio=g.Sum(x=>x.NewSeconds)/g.Sum(x=>x.OldSeconds),
                OldMPixPerSecond=g.Sum(x=>(long)x.W*x.H)/1e6/g.Sum(x=>x.OldSeconds),NewMPixPerSecond=g.Sum(x=>(long)x.W*x.H)/1e6/g.Sum(x=>x.NewSeconds),
                RawWorse=g.Sum(x=>x.RawWorse),VisibleWorse=g.Sum(x=>x.VisibleWorse),GpuDifferent=g.Sum(x=>x.GpuDifferent),ReferenceDifferent=g.Sum(x=>x.ReferenceDifferent),
                Modes=Enumerable.Range(0,9).Select(m=>g.Sum(x=>x.Modes[m])).ToArray(),
                DeltaDb=new{Unchanged=g.Count(x=>Math.Abs(x.NewDb-x.OldDb)<1e-9),UpToPointOne=g.Count(x=>x.NewDb-x.OldDb>1e-9&&x.NewDb-x.OldDb<0.1),PointOneToOne=g.Count(x=>x.NewDb-x.OldDb>=0.1&&x.NewDb-x.OldDb<1),OneToThree=g.Count(x=>x.NewDb-x.OldDb>=1&&x.NewDb-x.OldDb<3),ThreeOrMore=g.Count(x=>x.NewDb-x.OldDb>=3),Min=g.Min(x=>x.NewDb-x.OldDb),Median=Percentile(g.Select(x=>x.NewDb-x.OldDb),0.5),P90=Percentile(g.Select(x=>x.NewDb-x.OldDb),0.9),Max=g.Max(x=>x.NewDb-x.OldDb)}
            })});
        }
    }
    static double Percentile(IEnumerable<double> values,double q){var a=values.OrderBy(x=>x).ToArray();return a[(int)((a.Length-1)*q)];}
    static void VerifyReal(Native n,string output,IEnumerable<string> files)
    {
        var results=new List<object>();
        foreach(string file in files) {
            var image=Gpu.Png(file);var rgba=Pad(image.Rgba,image.W,image.H,out int w,out int h);
            var blocks=new byte[w*h];var reference=new byte[blocks.Length];
            long se,ce;fixed(byte* p=rgba)fixed(byte* d=blocks)se=n.Encode(p,w,h,0,d,0,h/4);
            fixed(byte* p=rgba)fixed(byte* d=reference)ce=n.Reference(p,w,h,0,d,0,h/4);
            Require(se==ce&&blocks.AsSpan().SequenceEqual(reference),"Full real C/ISPC mismatch: "+file);
            var isas=new List<string>();
            foreach(var target in n.Targets) {
                if(target.Name=="avx2"&&!System.Runtime.Intrinsics.X86.Avx2.IsSupported)continue;
                if(target.Name=="sse4"&&!System.Runtime.Intrinsics.X86.Sse41.IsSupported)continue;
                long te;fixed(byte* p=rgba)fixed(byte* d=reference)te=target.Encode(p,w,h,0,d,0,h/4,4);
                Require(te==se&&blocks.AsSpan().SequenceEqual(reference),"Full real ISA mismatch: "+target.Name);isas.Add(target.Name);
            }
            var dec=n.Unpack(blocks,w,h);Require(Se(rgba,dec)==se,"Full real returned error");
            int ps;fixed(byte* p=rgba)fixed(byte* b=blocks)ps=n.Quality(p,w,h,0,b);
            Require(Math.Abs(ps-(int)(Db(se,(long)w*h)*100))<=1,"Full real PSNR");
            var gpu=new List<object>();foreach(int warp in new[]{0,1}) {
                Gpu.CheckHr(Gpu.bc7lab_init(warp));var g=Gpu.Compare(blocks,w,h,dec);var c=Gpu.Compare(rgba,w,h,rgba,true);
                Require(g.Different==0&&c.Different==0,"Full real GPU mismatch");
                gpu.Add(new{WarpRequested=warp,Adapter=Gpu.Adapter,DifferentBytes=g.Different,MaxDelta=g.Max,ControlDifferent=c.Different});
            }
            results.Add(new{File=file,W=w,H=h,Blocks=blocks.Length/16,CReferenceDifferent=0,Isas=isas,Modes=Modes(blocks),Error=se,Psnr100=ps,Gpu=gpu});
            Console.WriteLine("Full image C/ISA/hardware/WARP passed: "+file);
        }
        Save(Path.Combine(output,"real-full-verification.json"),results);
    }
    static int Main(string[] args)
    {
        CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
        try {
            if(args.Length<5){Console.Error.WriteLine("selftest|bench new.dll before.dll gpu-directory output-directory [candidates max-files root ...]");return 2;}
            NativeLibrary.Load(Path.Combine(Path.GetFullPath(args[3]),"bc7lab_gpu.dll"));
            var n=new Native(args[1]);var old=new Native(args[2],true);Directory.CreateDirectory(args[4]);
            if(args[0]=="selftest")Selftest(n,old,args[4]);
            else if(args[0]=="verify")VerifyReal(n,args[4],args.Skip(5));
            else if(args[0]=="bench")Benchmark(n,old,args[4],int.Parse(args[5]),int.Parse(args[6]),args.Skip(7));else return 2;
            return 0;
        } catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }
}
