// 깊이 가림용 가리개(원래 스프라이트 렌더러): 최종 알파가 정확히 1 인 픽셀에만 깊이를 쓴다. 독립 셰이더(원본 코드 복사 아님).
// UV 는 Sprites/Tile 처럼 texcoord*(RepeatX,RepeatY)(_SfOccTile=1), Sprites/Default 는 texcoord 그대로. 뒤집기·키워드 있는 재질은 C# 에서 뺀다.
// 깊이 = 0.99 - _SfOccRank * _SfDepthScale (GpuDecoBatch 의 순위 깊이와 같은 식).
Shader "Hidden/StutterFix/GpuDecoOccluder"
{
    Properties
    {
        [PerRendererData] _MainTex ("Sprite", 2D) = "white" {}
        _Color ("Tint", Color) = (1,1,1,1)
        RepeatX ("Repeat X", Float) = 1
        RepeatY ("Repeat Y", Float) = 1
        _SfOccTile ("Tile UV", Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Transparent" "IgnoreProjector"="True" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite On ZTest LEqual ColorMask 0 Blend Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma only_renderers d3d11
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            sampler2D _MainTex;
            float4 _Color;
            float RepeatX, RepeatY, _SfOccTile;
            float _SfOccRank;
            float _SfDepthScale;
            struct appdata { float4 vertex:POSITION; float4 color:COLOR; float2 texcoord:TEXCOORD0; };
            struct v2f { float4 vertex:SV_POSITION; float2 uv:TEXCOORD0; nointerpolation float a:TEXCOORD1; };
            v2f vert(appdata v)
            {
                v2f o;
                o.vertex=UnityObjectToClipPos(v.vertex);
                float dn=0.99-_SfOccRank*_SfDepthScale;
#if defined(UNITY_REVERSED_Z)
                o.vertex.z=(1.0-dn)*o.vertex.w;
#else
                o.vertex.z=lerp(UNITY_NEAR_CLIP_VALUE,1.0,dn)*o.vertex.w;
#endif
                o.uv=_SfOccTile>0.5?v.texcoord*float2(RepeatX,RepeatY):v.texcoord;
                o.a=v.color.a*_Color.a;
                return o;
            }
            float4 frag(v2f i):SV_Target
            {
                float a=tex2D(_MainTex,i.uv).a*i.a;
                if(!(a>=1.0))discard;
                return 0;
            }
            ENDHLSL
        }
    }
}
