// -----------------------------------------------------------------------------
// GhostHandPass.hlsl
//
// What this file is for:
//   The shared vertex and fragment code of both passes of GhostHand.shader.
//   With GHOST_HIDDEN_PASS defined (pass 1, the parts hidden behind things) the
//   result is multiplied by _HiddenFade.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------
#pragma vertex Vert
#pragma fragment Frag
#pragma multi_compile_instancing
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

CBUFFER_START(UnityPerMaterial)
    half4 _BaseColor;
    half4 _RimColor;
    float _RimPower;
    float _HiddenFade;
CBUFFER_END

// Input: position and normal (already skinned by Unity for a skinned mesh).
struct Attributes
{
    float4 positionOS : POSITION;
    float3 normalOS : NORMAL;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

// Output: clip position, world position and world normal for the rim.
struct Varyings
{
    float4 positionCS : SV_POSITION;
    float3 positionWS : TEXCOORD0;
    float3 normalWS : TEXCOORD1;
    UNITY_VERTEX_OUTPUT_STEREO
};

// Transforms one vertex for the current eye.
Varyings Vert(Attributes input)
{
    Varyings output;
    UNITY_SETUP_INSTANCE_ID(input);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
    output.positionWS = TransformObjectToWorld(input.positionOS.xyz);
    output.positionCS = TransformWorldToHClip(output.positionWS);
    output.normalWS = TransformObjectToWorldNormal(input.normalOS);
    return output;
}

// Body colour plus a rim that grows where the surface turns away from the eye.
half4 Frag(Varyings input) : SV_Target
{
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
    float3 toEye = GetWorldSpaceNormalizeViewDir(input.positionWS);
    float rim = pow(1.0 - saturate(dot(normalize(input.normalWS), toEye)), _RimPower);
    half3 colour = lerp(_BaseColor.rgb, _RimColor.rgb, rim);
    half alpha = saturate(_BaseColor.a + rim * _RimColor.a);
#ifdef GHOST_HIDDEN_PASS
    alpha *= _HiddenFade;
#endif
    return half4(colour, alpha);
}
