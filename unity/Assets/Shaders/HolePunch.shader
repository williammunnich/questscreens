// -----------------------------------------------------------------------------
// HolePunch.shader
//
// What this file is for:
//   The Mac screens are composition-layer UNDERLAYS: the compositor draws them
//   behind the app's 3D picture and they show only where that picture is
//   see-through (alpha 0). With passthrough the 3D picture is see-through
//   everywhere, but the lake room (LakeView.cs) paints sky, floor and walls.
//   This shader draws an invisible "window" on each screen's rectangle: colour
//   and alpha 0, with depth, so the room behind the screen is wiped out there
//   while anything in front of the screen (hands, keyboard, menu) still draws.
//   Drawn just after ordinary solid objects (queue Geometry+10) so it replaces
//   room pixels that lie behind it.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------
Shader "QuestScreens/HolePunch"
{
    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Geometry+10" "RenderPipeline" = "UniversalPipeline" }
        Pass
        {
            Name "HolePunch"
            Tags { "LightMode" = "UniversalForward" }
            ZWrite On
            ZTest LEqual
            Cull Off
            Blend Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #pragma multi_compile _ STEREO_INSTANCING_ON STEREO_MULTIVIEW_ON
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes { float4 position : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Varyings { float4 position : SV_POSITION; UNITY_VERTEX_OUTPUT_STEREO };

            /// Transforms the vertex (stereo aware).
            Varyings Vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.position = TransformObjectToHClip(input.position.xyz);
                return output;
            }

            /// Fully transparent black: the underlay shows through here.
            half4 Frag(Varyings input) : SV_Target { return half4(0, 0, 0, 0); }
            ENDHLSL
        }
    }
}
