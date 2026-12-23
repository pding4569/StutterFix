using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace StutterFix
{
    internal static class TagIndex
    {
        internal static bool Enabled;
        internal static bool NativePlans;
        internal static long Hits,Compiled,Invalidations;
        private static AccessTools.FieldRef<Dictionary<string,List<scrDecoration>>,int> dictVersion;
        private static AccessTools.FieldRef<List<string>,int> listVersion;
        private static Dictionary<string,List<scrDecoration>> source;
        private static CompiledTagTable<scrDecoration> table;
        private static int version;
        // 곡 중에 하나씩 늘어나므로 ConditionalWeakTable 은 커질 때마다 다시 정리하느라 5ms 걸렸다(DDONGSSADA 281초, 2026-12-20).
        // 수명은 source/table 과 같다(Forget 이 함께 놓는다).
        private static Dictionary<ffxMoveDecorationsPlus,Plan> plans;
        private sealed class ByReference:IEqualityComparer<ffxMoveDecorationsPlus>
        {
            internal static readonly ByReference One=new ByReference();
            public bool Equals(ffxMoveDecorationsPlus a,ffxMoveDecorationsPlus b){return ReferenceEquals(a,b);}
            public int GetHashCode(ffxMoveDecorationsPlus x){return RuntimeHelpers.GetHashCode(x);}
        }
        private static int ExpectedEffects()
        {
            try{var vfx=scrVfxPlus.instance;return vfx!=null&&vfx.effects!=null?Math.Min(vfx.effects.Count,1<<18):0;}catch{return 0;}
        }
        private static PrimitiveIdStore primitive;
        internal static int PrimitiveUsed=>primitive?.Used??0;
        internal static int PrimitiveCapacity=>primitive?.Capacity??0;
        internal sealed class Plan
        {
            internal List<string> Tags;internal int Version;internal int[] Ids;
            internal PrimitiveIdStore.Slice NativeIds;
        }
        internal static void Configure(bool enabled,bool nativePlans=false)
        {
            if(Enabled==enabled&&NativePlans==nativePlans)return;
            Forget();Enabled=enabled;NativePlans=nativePlans;
        }
        internal static bool Install(Harmony harmony)
        {
            try
            {
                var method=AccessTools.Method(typeof(scnGame),"FinishCustomLevelLoading",new[]{typeof(int),typeof(bool)});
                if(method==null)return false;
                harmony.Patch(method,postfix:new HarmonyMethod(typeof(TagIndex),nameof(Begin)){priority=Priority.Last});
                // 버전 필드 접근자(동적 메서드 생성·검사)를 켤 때 미리 만든다: 첫 재생 시작 프레임(FinishCustomLevelLoading)에 약 5ms 였다(HELLO 2026-11-24)
                InitVersions();
                // New map loading already calls Forget through FastMove.ForgetLevel.
                // Do not duplicate that existing lifecycle patch.
                var quit=AccessTools.Method(typeof(scrController),"QuitToMainMenu");
                if(quit!=null)harmony.Patch(quit,prefix:new HarmonyMethod(typeof(TagIndex),nameof(Forget)));
                return true;
            }
            catch{Forget();return false;}
        }
        private static bool InitVersions()
        {
            if(dictVersion!=null && listVersion!=null)return true;
            try
            {
                var d=typeof(Dictionary<string,List<scrDecoration>>);var l=typeof(List<string>);
                string df=AccessTools.Field(d,"_version")!=null?"_version":"version";
                string lf=AccessTools.Field(l,"_version")!=null?"_version":"version";
                dictVersion=AccessTools.FieldRefAccess<Dictionary<string,List<scrDecoration>>,int>(df);
                listVersion=AccessTools.FieldRefAccess<List<string>,int>(lf);
                // Some runtimes do not version value replacement. Disable the
                // candidate on those runtimes instead of trusting stale rows.
                var probe=new Dictionary<string,List<scrDecoration>>();
                probe.Add("x",new List<scrDecoration>());int v=dictVersion(probe);
                probe["x"]=new List<scrDecoration>();if(v==dictVersion(probe))throw new NotSupportedException("Unversioned dictionary replacement");
                v=dictVersion(probe);probe.Remove("x");if(v==dictVersion(probe))throw new NotSupportedException("Unversioned dictionary removal");
                probe.Add("x",null);v=dictVersion(probe);probe.Clear();if(v==dictVersion(probe))throw new NotSupportedException("Unversioned dictionary clear");
                var lp=new List<string>{"x"};v=listVersion(lp);lp[0]="y";if(v==listVersion(lp))throw new NotSupportedException("Unversioned list replacement");
                return true;
            }
            catch{dictVersion=null;listVersion=null;return false;}
        }
        internal static void Begin()
        {
            Forget();if(!Enabled)return;
            try
            {
                if(!InitVersions()){Lg.I("[태그 색인] 변경 감지 불가: 기존 조회 사용");return;}
                var mgr=scrDecorationManager.instance;if(mgr==null)return;
                var src=mgr.taggedDecorations;if(src==null)return;
                int v=dictVersion(src);var built=new CompiledTagTable<scrDecoration>(src);
                if(v!=dictVersion(src))return;
                plans=new Dictionary<ffxMoveDecorationsPlus,Plan>(ExpectedEffects(),ByReference.One);source=src;version=v;table=built;
                // 효과를 미리 찾으려는 장면 전체 훑기(FindObjectsOfType)는 엔진 안에서 80ms 걸려 곡 시작 끊김이 됐다(HELLO, 2026-11-22 프로파일; 에셋 포함/정렬 여부와 무관). 효과별 계획은 TryPlan 이 처음 쓸 때 만든다(효과당 약 2us). 정수 영역(실험)만 총 개수를 미리 알아야 해서 그때만 훑는다.
                var effects=NativePlans?UnityEngine.Object.FindObjectsByType<ffxMoveDecorationsPlus>(UnityEngine.FindObjectsInactive.Include,UnityEngine.FindObjectsSortMode.None):null;
                if(NativePlans)
                {
                    long count=0;
                    foreach(var fx in effects)
                    {
                        if(fx==null||!ReferenceEquals(FastMove.ManagerForIndex(fx),mgr))continue;
                        var tags=FastMove.TagsForIndex(fx);if(tags!=null)count+=tags.Count;
                        if(count>=2*1024*1024)break;
                    }
                    try{primitive=new PrimitiveIdStore((int)Math.Max(1L,Math.Min(2*1024*1024,count)));}catch{primitive=null;}
                }
                int prepared=0;
                if(effects!=null)foreach(var fx in effects)
                {
                    if(fx==null||!ReferenceEquals(FastMove.ManagerForIndex(fx),mgr))continue;
                    var tags=FastMove.TagsForIndex(fx);if(tags==null)continue;
                    try
                    {
                        plans.Add(fx,BuildPlan(tags));
                        Compiled++;prepared++;
                    }
                    catch{ /* A malformed effect remains on the original path. */ }
                }
                if(v!=dictVersion(src)){Forget();return;}
                Lg.I("[태그 색인] 준비 "+built.Rows.Length+"개, 효과 "+prepared+"개");
            }
            catch{Forget();}
        }
        // 곡 중: 앞으로 시작할 효과의 표를 프레임마다 조금씩 미리 만든다. 효과는 대개 한 번만 나와서, 시작할 때 만들면 효과가 몰린 프레임에 한꺼번에 든다
        // (DD 279~293초 긴 프레임에서 0.3ms). 시작할 때 목록과 버전을 다시 확인하므로 그사이 바뀌면 그때 새로 만든다.
        internal static bool Ahead=true;internal static long AheadBuilt;
        private static int aheadAt;private static object aheadOf;
        private static readonly AccessTools.FieldRef<scrVfxPlus,int> vfxAt=AccessTools.FieldRefAccess<scrVfxPlus,int>("currentVfxIndex");
        internal static void Tick()
        {
            if(!Ahead||!Enabled||table==null||!Hitch.Playing)return;
            try
            {
                var vfx=scrVfxPlus.instance;if((object)vfx==null)return;var all=vfx.effects;if(all==null)return;
                int now=vfxAt(vfx);if(!ReferenceEquals(aheadOf,plans)||aheadAt<now||aheadAt>now+AheadMax){aheadOf=plans;aheadAt=now;}
                if(source==null||dictVersion(source)!=version)return;
                int end=Math.Min(all.Count,Math.Min(now+AheadMax,aheadAt+128));
                for(int built=0;aheadAt<end&&built<24;aheadAt++)
                {
                    var fx=all[aheadAt] as ffxMoveDecorationsPlus;if((object)fx==null||plans.ContainsKey(fx))continue;
                    var tags=FastMove.TagsForIndex(fx);if(tags==null)continue;
                    plans.Add(fx,BuildPlan(tags));Compiled++;AheadBuilt++;built++;
                }
            }
            catch{Ahead=false;}
        }
        private const int AheadMax=8192;
        internal static bool TryPlan(ffxMoveDecorationsPlus fx,Dictionary<string,List<scrDecoration>> dict,List<string> tags,out Plan plan)
        {
            plan=null;if(!Enabled||table==null||tags==null)return false;
            try
            {
                if(!ReferenceEquals(source,dict)||dictVersion(dict)!=version)
                {Invalidations++;Forget();return false;}
                int v=listVersion(tags);Plan p;
                if(!plans.TryGetValue(fx,out p))
                {
                    p=BuildPlan(tags);
                    plans.Add(fx,p);Compiled++;
                }
                else if(!ReferenceEquals(p.Tags,tags)||p.Version!=v)
                {
                    p=BuildPlan(tags);plans.Remove(fx);plans.Add(fx,p);Compiled++;
                }
                plan=p;Hits++;return true;
            }
            catch{Forget();return false;}
        }
        private static Plan BuildPlan(List<string> tags)
        {
            var p=new Plan{Tags=tags,Version=listVersion(tags)};
            if(!table.CompileNative(tags,primitive,out p.NativeIds))p.Ids=table.Compile(tags);
            return p;
        }
        internal static bool Get(Plan plan,int tag,Dictionary<string,List<scrDecoration>> original,out List<scrDecoration> row)
        {
            int id;
            if(plan.Ids!=null)id=plan.Ids[tag];
            else if(!plan.NativeIds.TryGet(tag,out id))return original.TryGetValue(plan.Tags[tag],out row);
            row=id<0?null:table.Rows[id];return id>=0;
        }
        internal static void Forget()
        {
            source=null;table=null;plans=null;
            var owned=primitive;primitive=null;
            try{owned?.Dispose();}catch{ /* Slices keep the owner alive; allocator finalization remains safe. */ }
        }
        internal static void Shutdown(){Enabled=NativePlans=false;Forget();}
#if DEV || AUTOTEST
        internal static string VerifyPrimitivePlans()
        {
            if(!Enabled||table==null||source==null||plans==null)return "available=0";
            int effects=0,native=0,values=0,mismatch=0,skipped=0;
            foreach(var fx in UnityEngine.Resources.FindObjectsOfTypeAll<ffxMoveDecorationsPlus>())
            {
                if(fx==null)continue;Plan p;
                if(!plans.TryGetValue(fx,out p)){skipped++;continue;}effects++;if(p.Ids==null)native++;
                if(p.Tags==null||p.Version!=listVersion(p.Tags)||dictVersion(source)!=version){mismatch++;continue;}
                for(int i=0;i<p.Tags.Count;i++)
                {
                    List<scrDecoration> expected,actual;bool a=source.TryGetValue(p.Tags[i],out expected),b=Get(p,i,source,out actual);
                    values++;if(a!=b||!ReferenceEquals(expected,actual))mismatch++;
                }
            }
            return "available=1 effects="+effects+" native_plans="+native+" values="+values+" mismatch="+mismatch+" skipped_not_current="+skipped+" primitive_ints="+PrimitiveUsed+" objects_modified=0";
        }
        internal static string PrimitiveLifetimeFixture()
        {
            var owned=primitive;
            if(owned==null)return "available=0";
            PrimitiveIdStore.Slice sample=default;bool found=false;
            foreach(var fx in UnityEngine.Resources.FindObjectsOfTypeAll<ffxMoveDecorationsPlus>())
            {
                Plan p;if(fx!=null&&plans.TryGetValue(fx,out p)&&p.Ids==null&&p.NativeIds.Count>0)
                {sample=p.NativeIds;found=true;break;}
            }
            bool before=found&&sample.TryGet(0,out _);Forget();
            bool after=sample.TryGet(0,out _),released=!owned.Active;
            return "available=1 prior_slice_readable="+before+" stale_slice_readable="+after+" owned_released="+released+" used_ints="+PrimitiveUsed+" game_objects_modified=0";
        }
#endif
    }
}
