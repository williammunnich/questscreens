// -----------------------------------------------------------------------------
// GhostHand.shader
//
// What this file is for:
//   The look of the virtual hands (HandModel.cs draws Meta's hand mesh with it):
//   a translucent light-blue body with a brighter rim towards the edges, like
//   the Quest's own hands. Two passes, drawn after everything else:
//     1. where the hand is BEHIND something (desk, keyboard, menu, a handle):
//        a fainter see-through hand (ZTest Greater, opacity x _HiddenFade), so
//        the hand is never lost but you can tell it is behind;
//     2. where nothing covers it: the normal ghost hand (ZTest LEqual).
//   (user request, 2026-11-27: hands were hidden by other things; "make a
//   translucent cutout behind that thing".)
//   URP draws a shader's "SRPDefaultUnlit" pass and its "UniversalForward"
//   pass, which is how both passes run. The shared code is GhostHandPass.hlsl.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------
Shader "QuestScreens/GhostHand"
{
    Properties
    {
        _BaseColor ("Body colour (alpha = opacity)", Color) = (0.62, 0.74, 1.0, 0.28)
        _RimColor ("Rim colour (alpha = rim opacity)", Color) = (0.85, 0.92, 1.0, 0.85)
        _RimPower ("Rim sharpness", Float) = 2.5
        _HiddenFade ("Opacity where hidden behind things", Range(0, 1)) = 0.45
    }
    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Overlay" "RenderPipeline" = "UniversalPipeline" }

        // Pass 1: the parts behind other objects, faint.
        Pass
        {
            Tags { "LightMode" = "SRPDefaultUnlit" }
            ZWrite Off
            ZTest Greater
            Cull Back
            Blend SrcAlpha OneMinusSrcAlpha

            HLSLPROGRAM
            #define GHOST_HIDDEN_PASS 1
            #include_with_pragmas "GhostHandPass.hlsl"
            ENDHLSL
        }

        // Pass 2: the visible parts, full ghost look.
        Pass
        {
            Tags { "LightMode" = "UniversalForward" }
            ZWrite Off
            ZTest LEqual
            Cull Back
            Blend SrcAlpha OneMinusSrcAlpha

            HLSLPROGRAM
            #include_with_pragmas "GhostHandPass.hlsl"
            ENDHLSL
        }
    }
}
