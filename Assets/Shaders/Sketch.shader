// Adapted from Daniel Ilett's Sketch effect. See Assets/SketchTutorial-LICENSE.txt.
Shader "DanielIlett/Sketch"
{
    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" }
        ZWrite Off
        ZTest Always
        Cull Off

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

        int _KernelSize;
        int _BlurStepSize;
        float _Spread;
        float _DepthSensitivity;
        float4 _SketchTexelSize;

        bool IsBackground(float depth)
        {
            #if UNITY_REVERSED_Z
                return depth <= 0.000001;
            #else
                return depth >= 0.999999;
            #endif
        }

        float BlurShadow(float2 uv, float2 direction)
        {
            float centerDepth = SampleSceneDepth(uv);
            if (IsBackground(centerDepth))
                return 1.0;
            float total = 0.0;
            float weightSum = 0.0;
            int radius = max(1, (_KernelSize - 1) / 2);
            float variance = max(_Spread * _Spread, 0.0001);
            [loop]
            for (int offset = -radius; offset <= radius; offset += max(_BlurStepSize, 1))
            {
                float2 sampleUV = uv + direction * offset;
                float depth = SampleSceneDepth(sampleUV);
                if (!IsBackground(depth) && abs(centerDepth - depth) < _DepthSensitivity)
                {
                    float weight = exp(-float(offset * offset) / (2.0 * variance));
                    total += weight * SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, sampleUV).r;
                    weightSum += weight;
                }
            }
            return weightSum > 0.00001 ? total / weightSum
                : SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv).r;
        }
        ENDHLSL

        Pass
        {
            Name "Sketch Main"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareNormalsTexture.hlsl"

            TEXTURE2D(_SketchTexture);
            TEXTURE2D_X(_SketchShadowmapTexture);
            float4 _SketchColor;
            float2 _SketchTiling;
            float2 _SketchThresholds;
            float _CrossHatching;

            float4 TriplanarSample(float3 positionWS, float3 normalWS, float2x2 rotation)
            {
                float2 uvX = mul(rotation, positionWS.zy * _SketchTiling);
                float2 uvY = mul(rotation, positionWS.xz * _SketchTiling);
                float2 uvZ = mul(rotation, positionWS.xy * _SketchTiling);
                uvX.x *= normalWS.x < 0 ? -1 : 1;
                uvY.x *= normalWS.y < 0 ? -1 : 1;
                uvZ.x *= normalWS.z >= 0 ? -1 : 1;
                float3 weights = pow(abs(normalWS), 10.0);
                weights /= max(dot(weights, float3(1, 1, 1)), 0.00001);
                return SAMPLE_TEXTURE2D(_SketchTexture, sampler_LinearRepeat, uvX) * weights.x
                    + SAMPLE_TEXTURE2D(_SketchTexture, sampler_LinearRepeat, uvY) * weights.y
                    + SAMPLE_TEXTURE2D(_SketchTexture, sampler_LinearRepeat, uvZ) * weights.z;
            }

            float4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float2 uv = input.texcoord;
                float4 color = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv);
                float depth = SampleSceneDepth(uv);
                if (IsBackground(depth))
                    return color;
                #if !UNITY_REVERSED_Z
                    depth = lerp(UNITY_NEAR_CLIP_VALUE, 1.0, depth);
                #endif
                float3 normalWS = SampleSceneNormals(uv);
                if (dot(normalWS, normalWS) < 0.00001)
                    return color;
                normalWS = normalize(normalWS);
                float3 positionWS = ComputeWorldSpacePosition(uv, depth, UNITY_MATRIX_I_VP);
                float4 hatch = saturate(TriplanarSample(positionWS, normalWS, float2x2(1, 0, 0, 1)));
                if (_CrossHatching > 0.5)
                {
                    float4 second = saturate(TriplanarSample(positionWS, normalWS, float2x2(0, -1, 1, 0)));
                    hatch.rgb = saturate(hatch.rgb + second.rgb);
                    hatch.a = max(hatch.a, second.a);
                }
                hatch *= _SketchColor;
                float shadow = 1.0 - SAMPLE_TEXTURE2D_X(_SketchShadowmapTexture, sampler_LinearClamp, uv).r;
                float upper = max(_SketchThresholds.y, _SketchThresholds.x + 0.00001);
                shadow = smoothstep(_SketchThresholds.x, upper, shadow);
                return float4(lerp(color.rgb, hatch.rgb, shadow * hatch.a), color.a);
            }
            ENDHLSL
        }
        Pass
        {
            Name "Horizontal Blur"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragHorizontal
            float4 FragHorizontal(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                return float4(BlurShadow(input.texcoord, float2(_SketchTexelSize.x, 0)).xxx, 1);
            }
            ENDHLSL
        }
        Pass
        {
            Name "Vertical Blur"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragVertical
            float4 FragVertical(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                return float4(BlurShadow(input.texcoord, float2(0, _SketchTexelSize.y)).xxx, 1);
            }
            ENDHLSL
        }
        Pass
        {
            Name "Copy Screen Space Shadows"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragShadows
            TEXTURE2D_X(_ScreenSpaceShadowmapTexture);
            float4 FragShadows(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                return SAMPLE_TEXTURE2D_X(_ScreenSpaceShadowmapTexture, sampler_LinearClamp, input.texcoord).rrrr;
            }
            ENDHLSL
        }
    }
}
