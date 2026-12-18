// The URP form of MikanXR/StencilHoldout. A stencil in the color pass writes depth and nothing
// else: the color target is cleared to transparent black, so a holdout keeps alpha 0 where it
// covers the frame and depth-rejects whatever the editor's video should show through it. The
// DepthOnly and DepthNormals passes put it in the camera depth texture when URP builds that
// texture in a prepass, so the stencil lands in the published depth either way.
Shader "MikanXR/StencilHoldoutURP"
{
    Properties
    {
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 2
    }
    SubShader
    {
        Tags { "RenderType" = "MikanStencil" "Queue" = "Geometry-10" "RenderPipeline" = "UniversalPipeline" }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        CBUFFER_START(UnityPerMaterial)
        float _Cull;
        CBUFFER_END

        struct Attributes
        {
            float4 positionOS : POSITION;
            float3 normalOS : NORMAL;
        };

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float3 normalWS : TEXCOORD0;
        };

        Varyings vert(Attributes input)
        {
            Varyings output;
            output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
            output.normalWS = TransformObjectToWorldNormal(input.normalOS);
            return output;
        }

        half4 fragZero(Varyings input) : SV_Target
        {
            return half4(0, 0, 0, 0);
        }

        half4 fragDepth(Varyings input) : SV_Target
        {
            return input.positionCS.z;
        }

        half4 fragNormals(Varyings input) : SV_Target
        {
            return half4(normalize(input.normalWS), 0);
        }
        ENDHLSL

        Pass
        {
            Name "Holdout"
            Tags { "LightMode" = "UniversalForward" }
            Cull [_Cull]
            ZWrite On
            ZTest LEqual
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment fragZero
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            Cull [_Cull]
            ZWrite On
            ColorMask R

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment fragDepth
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            Cull [_Cull]
            ZWrite On

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment fragNormals
            ENDHLSL
        }
    }
    Fallback Off
}
