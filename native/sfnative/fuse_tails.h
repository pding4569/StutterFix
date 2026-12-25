#pragma once
// 뒤에 이어 붙여도 되는 게임 필터의 픽셀 셰이더 지문(FNV-1a 64, 바이트코드 전체). 앞 그림을 같은 자리에서만 읽고, 게임 코드가 그 그림을 한 번만 그리는 것만 넣었다
// (tools/fusecheck 로 자리, 게임 코드로 그리는 횟수를 확인). 게임이 셰이더를 바꾸면 지문이 달라져 잇지 않는다. 오름차순
#include <cstdint>
static const uint64_t fuseTails[]={
    0x06ced7f685e763e0ull,   // _Colors_DarkColor
    0x1484e330d490d3c3ull,   // _Vision_Warp
    0x16077099834e222dull,   // _Color_Sepia
    0x1ef8172af4d43d21ull,   // _Gradients_Ansi
    0x2746b57c6468e8fbull,   // _FX_Psycho
    0x27f98f418862d374ull,   // _Colors_NewPosterize
    0x2be92ec083210b4bull,   // _Gradients_Desert
    0x2d84fd560a8d7186ull,   // _Colors_Adjust_ColorRGB
    0x2d959fb03bb3b579ull,   // _Gradients_Hue
    0x2deac8d851f4dfb9ull,   // _Oculus_ThermaVision
    0x39b90612466b3e99ull,   // _FX_DigitalMatrix
    0x42a39c49fad17965ull,   // _TV_WideScreenCircle
    0x42a8f0c6afd9808bull,   // _Film_Grain
    0x533b1a814a876c08ull,   // _Color_GrayScale
    0x576195d01995dc23ull,   // _Color_YUV
    0x59728cbb57e9192cull,   // _FX_ZebraColor
    0x62adf3ac52a11dcfull,   // _TV_Horror
    0x6723dfea221620a4ull,   // _TV_WideScreenHorizontal
    0x67db576ed49a7b7bull,   // Legacy_FX_Funk
    0x6813eff51434af52ull,   // Legacy_Color_GrayScale
    0x6a4f2f038f522ff6ull,   // _Color_Noise
    0x6ee546ad7b050350ull,   // Legacy_Atmosphere_Snow_8bits
    0x70b19788e3801ba2ull,   // _TV_Old
    0x70c37bda2fa170eaull,   // _FX_InverChromiLum
    0x7821634e31ddbc76ull,   // _TV_PlanetMars
    0x7cb6933504be53aaull,   // _Color_BrightContrastSaturation
    0x7e664f3fc484381bull,   // Legacy_TV_Posterize
    0x833fb701bd92a078ull,   // _TV_WideScreenHV
    0x8566e2e444713d5bull,   // _TV_WideScreenVertical
    0x94e8ef6dcabcda66ull,   // _Colors_Adjust_PreFilters
    0x99b2257d0d14ac44ull,   // _Color_RGB
    0x9ebdcc4bcaf7b057ull,   // _Film_ColorPerfection
    0xa016bf5aae171381ull,   // _Colors_Adjust_FullColors
    0xa162945ef760c3abull,   // _Gradients_Tech
    0xa5952c9f5ed3a593ull,   // _Colors_RgbClamp
    0xa75006aefeb01439ull,   // _Vision_Crystal
    0xa7eef053de3de95full,   // _FX_Spot
    0xad472e8ddc838942ull,   // _Colors_Threshold
    0xb139a14678795fb4ull,   // Legacy_Film_Grain
    0xb5d2730eb31f203full,   // _NightVision_4
    0xb65d8fa40e6a7cf2ull,   // _Drawing_Comics
    0xbca3d1c7054502baull,   // _Vision_Rainbow
    0xbfa8a09fa432aa13ull,   // _Color_Invert
    0xc43bc1a45c00b3a3ull,   // _Light_Rainbow2
    0xc97377527f9727f0ull,   // _Gradients_Rainbow
    0xca10c07f0ded849cull,   // _Gradients_NeonGradient
    0xce6035eb124617d3ull,   // _Colors_BleachBypass
    0xd090cf826ac0df1cull,   // _FX_Funk
    0xd2ed29444dd3a233ull,   // _Color_Contrast
    0xdd0942e06658ce4full,   // Legacy_Color_Invert
    0xde1ab5033dd2100dull,   // _Light_Rainbow
    0xe45b9867f5c26e5dull,   // _Gradients_Stripe
    0xe61a7d26eb0b5332ull,   // _Gradients_ElectricGradient
    0xeaab059442f97804ull,   // _Gradients_FireGradient
    0xf32fa307138c7228ull,   // _TV_Posterize
    0xf425fa14aa74a945ull,   // Legacy_Color_Sepia
    0xfb11c2fac5a74cbdull,   // Legacy_Color_Contrast
    0xfdfdd38cbd5c1dbfull,   // _Gradients_Therma
};
// 그중 검은 띠를 두르는 것(WideScreenCircle, Horizontal, HV, Vertical)
static const uint64_t fuseBars[]={ 0x42a39c49fad17965ull, 0x6723dfea221620a4ull, 0x833fb701bd92a078ull, 0x8566e2e444713d5bull };
