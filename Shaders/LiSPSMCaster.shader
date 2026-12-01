// Shadow caster used by LiSPSMShadowPass as an override shader: the renderers keep their own material
// properties (alpha clipping), but the vertex position goes through the LiSPSM matrix instead of HDRP's
// view-projection. Depth is clamped (ZClip False) so casters between the light and the focused body B
// still occlude, which lets B stay tight along the light direction.
Shader "Hidden/LiSPSM/Caster"
{
    Properties
    {
        [HideInInspector] _BaseColorMap("Base Map", 2D) = "white" {}
        [HideInInspector] _BaseColor("Base Color", Color) = (1, 1, 1, 1)
        [HideInInspector] _AlphaCutoffEnable("Alpha Cutoff Enable", Float) = 0
        [HideInInspector] _AlphaCutoff("Alpha Cutoff", Float) = 0.5
        [HideInInspector] _UseShadowThreshold("Use Shadow Threshold", Float) = 0
        [HideInInspector] _AlphaCutoffShadow("Alpha Cutoff Shadow", Float) = 0.5
    }

    SubShader
    {
        Tags { "RenderPipeline" = "HDRenderPipeline" }

        Pass
        {
            Name "LiSPSMCaster"

            // Both faces: avoids depending on the winding flip of the Y-flipped render-texture projection,
            // and keeps thin single-sided geometry casting.
            Cull Off
            ZWrite On
            ZTest LEqual
            ZClip False
            ColorMask 0

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
            #include "Packages/com.unity.render-pipelines.high-definition/Runtime/ShaderLibrary/ShaderVariables.hlsl"

            // Camera-relative world position -> device clip space of the LiSPSM map (Y flipped for render textures).
            // Same matrix as the receivers use, so precision does not depend on the distance to the world origin.
            float4x4 _LiSPSM_CasterVP;

            // Loose uniforms filled from the original material (HDRP/Lit names).
            TEXTURE2D(_BaseColorMap);
            SAMPLER(sampler_BaseColorMap);
            float4 _BaseColorMap_ST;
            float4 _BaseColor;
            float _AlphaCutoffEnable;
            float _AlphaCutoff;
            float _UseShadowThreshold;
            float _AlphaCutoffShadow;

            struct Attributes
            {
                float3 positionOS : POSITION;
                float2 uv0 : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv0 : TEXCOORD0;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                // Camera-relative in HDRP: the pass runs at Before Rendering, with this camera's constants bound.
                float3 positionRWS = TransformObjectToWorld(input.positionOS);
                output.positionCS = mul(_LiSPSM_CasterVP, float4(positionRWS, 1.0));
                output.uv0 = input.uv0 * _BaseColorMap_ST.xy + _BaseColorMap_ST.zw;
                return output;
            }

            float4 Frag(Varyings input) : SV_Target
            {
                UNITY_BRANCH
                if (_AlphaCutoffEnable > 0.5)
                {
                    float alpha = SAMPLE_TEXTURE2D(_BaseColorMap, sampler_BaseColorMap, input.uv0).a * _BaseColor.a;
                    float cutoff = _UseShadowThreshold > 0.5 ? _AlphaCutoffShadow : _AlphaCutoff;
                    clip(alpha - cutoff);
                }
                return 0;
            }
            ENDHLSL
        }
    }
}
