// The URP form of MikanXR/PackDepthRGBA: packs the camera depth texture it is blitted from into
// the RGBA8 encoding the MikanXR editor reads as PACK_DEPTH_RGBA. Linear eye depth normalized
// between the camera's near and far planes, clamped below 1, spread over four bytes.
Shader "MikanXR/PackDepthRGBAURP"
{
    Properties
    {
        _MikanZNear ("Near", Float) = 0.1
        _MikanZFar ("Far", Float) = 20.0
    }
    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" }
        Pass
        {
            ZTest Always Cull Off ZWrite Off

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

            float _MikanZNear;
            float _MikanZFar;

            float4 frag(Varyings input) : SV_Target
            {
                float rawDepth = SAMPLE_TEXTURE2D_X_LOD(_BlitTexture, sampler_PointClamp, input.texcoord, 0).r;
                float eyeDepth = LinearEyeDepth(rawDepth, _ZBufferParams);
                float zNorm = (eyeDepth - _MikanZNear) / (_MikanZFar - _MikanZNear);
                zNorm = clamp(zNorm, 0.0, 0.999999);

                float4 encoded = frac(float4(1.0, 255.0, 65025.0, 16581375.0) * zNorm);
                encoded -= encoded.yzww * float4(1.0 / 255.0, 1.0 / 255.0, 1.0 / 255.0, 0.0);
                return encoded;
            }
            ENDHLSL
        }
    }
    Fallback Off
}
