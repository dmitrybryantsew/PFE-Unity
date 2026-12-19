// Flash BlendMode.SCREEN sprite shader for the main menu (sparks, inner glows, groza clouds).
// Supports optional soft alpha-channel masking (Flash cacheAsBitmap mask: tuchi.mask = maska)
// using a world-space mask texture bounds rect so URP 2D/Forward renderers need no stencil setup.
Shader "PFE/MainMenu/Screen"
{
    Properties
    {
        [PerRendererData] _MainTex ("Sprite Texture", 2D) = "white" {}
        _Color ("Tint", Color) = (1, 1, 1, 1)
        _MaskTex ("Soft Mask Texture (Alpha)", 2D) = "white" {}
        _MaskBounds ("Mask World Bounds (minX, minY, invW, invH)", Vector) = (0, 0, 1, 1)
        _UseSoftMask ("Use Soft Mask", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "Queue" = "Transparent"
            "RenderType" = "Transparent"
            "IgnoreProjector" = "True"
            "PreviewType" = "Plane"
            "RenderPipeline" = "UniversalPipeline"
        }

        // Exact Screen blend: out = src + dst * (1 - src).
        // When src.rgb == 0 (transparent or black), dst is untouched.
        Blend One OneMinusSrcColor
        Cull Off
        ZWrite Off
        ZTest LEqual

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        TEXTURE2D(_MainTex);
        SAMPLER(sampler_MainTex);
        TEXTURE2D(_MaskTex);
        SAMPLER(sampler_MaskTex);

        CBUFFER_START(UnityPerMaterial)
            float4 _MainTex_ST;
            half4 _Color;
            float4 _MaskBounds;
            float _UseSoftMask;
        CBUFFER_END

        struct Attributes
        {
            float4 positionOS : POSITION;
            float2 uv : TEXCOORD0;
            half4 color : COLOR;
        };

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
            float2 worldXY : TEXCOORD1;
            half4 color : COLOR;
        };

        Varyings Vert(Attributes input)
        {
            Varyings output = (Varyings)0;
            VertexPositionInputs positions = GetVertexPositionInputs(input.positionOS.xyz);
            output.positionCS = positions.positionCS;
            output.uv = TRANSFORM_TEX(input.uv, _MainTex);
            output.worldXY = positions.positionWS.xy;
            output.color = input.color * _Color;
            return output;
        }

        half4 Frag(Varyings input) : SV_Target
        {
            half4 tex = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, input.uv) * input.color;

            if (_UseSoftMask > 0.5)
            {
                float2 maskUV = (input.worldXY - _MaskBounds.xy) * _MaskBounds.zw;
                if (maskUV.x < 0.0 || maskUV.x > 1.0 || maskUV.y < 0.0 || maskUV.y > 1.0)
                {
                    return half4(0.0, 0.0, 0.0, 0.0);
                }
                half maskAlpha = SAMPLE_TEXTURE2D(_MaskTex, sampler_MaskTex, maskUV).a;
                tex.a *= maskAlpha;
            }

            half3 screenRgb = saturate(tex.rgb * tex.a);
            return half4(screenRgb, 1.0);
        }
        ENDHLSL

        Pass
        {
            Name "MainMenuScreen2D"
            Tags { "LightMode" = "Universal2D" }
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            ENDHLSL
        }

        Pass
        {
            Name "MainMenuScreenForward"
            Tags { "LightMode" = "UniversalForward" }
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            ENDHLSL
        }
    }

    Fallback Off
}
