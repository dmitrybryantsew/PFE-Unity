// Reproduces Flash's nested magic aura container (SWF symbols 445 horn.magic, 463 pistol.magic,
// 466 pistol.magic2): a BlendMode.SCREEN container holding d1 outline glow (220x220) multiplied
// by d2 rotating/scaled magic_krug (200x200, BlendMode.MULTIPLY).
//
// Evaluating glow * rotated(krug) inside one screen-blended pass prevents magic_krug from
// painting a giant circular green blob outside the horn/pistol contour.
Shader "PFE/MainMenu/MagicAura"
{
    Properties
    {
        [PerRendererData] _MainTex ("Glow Outline (220x220)", 2D) = "white" {}
        _KrugTex ("Magic Krug Plasma (200x200)", 2D) = "white" {}
        _Color ("Tint", Color) = (1, 1, 1, 1)
        _GlowSize ("Glow Texture Size (px)", Float) = 220
        _KrugSize ("Krug Texture Size (px)", Float) = 200
        _KrugScale ("Krug Scale", Float) = 1.0
        _KrugAngleRad ("Krug Rotation (rad, Flash CW)", Float) = 0.0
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

        // Outer Flash container blendMode = "screen": out = src + dst * (1 - src).
        Blend One OneMinusSrcColor
        Cull Off
        ZWrite Off
        ZTest LEqual

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        TEXTURE2D(_MainTex);
        SAMPLER(sampler_MainTex);
        TEXTURE2D(_KrugTex);
        SAMPLER(sampler_KrugTex);

        CBUFFER_START(UnityPerMaterial)
            float4 _MainTex_ST;
            half4 _Color;
            float _GlowSize;
            float _KrugSize;
            float _KrugScale;
            float _KrugAngleRad;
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
            half4 color : COLOR;
        };

        Varyings Vert(Attributes input)
        {
            Varyings output = (Varyings)0;
            VertexPositionInputs positions = GetVertexPositionInputs(input.positionOS.xyz);
            output.positionCS = positions.positionCS;
            output.uv = TRANSFORM_TEX(input.uv, _MainTex);
            output.color = input.color * _Color;
            return output;
        }

        half4 Frag(Varyings input) : SV_Target
        {
            half4 glow = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, input.uv) * input.color;
            if (glow.a <= 0.001)
            {
                return half4(0.0, 0.0, 0.0, 0.0);
            }

            // Centered Flash pixel coordinates (X right, Y down).
            float2 p = float2(input.uv.x - 0.5, 0.5 - input.uv.y) * _GlowSize;

            // Inverse of Flash clockwise rotation by _KrugAngleRad.
            float s = sin(_KrugAngleRad);
            float c = cos(_KrugAngleRad);
            float2 q = float2(c * p.x + s * p.y, -s * p.x + c * p.y);

            float denom = max(0.001, _KrugScale * _KrugSize);
            float2 krugUV = float2(q.x / denom + 0.5, 0.5 - q.y / denom);

            if (krugUV.x < 0.0 || krugUV.x > 1.0 || krugUV.y < 0.0 || krugUV.y > 1.0)
            {
                return half4(0.0, 0.0, 0.0, 0.0);
            }

            half4 krug = SAMPLE_TEXTURE2D(_KrugTex, sampler_KrugTex, krugUV);

            // Inside Flash's screen group, krug multiplies over the glow silhouette on a black buffer.
            half3 glowPremul = glow.rgb * glow.a;
            half3 composed = saturate(glowPremul * (krug.rgb * krug.a));
            return half4(composed, 1.0);
        }
        ENDHLSL

        Pass
        {
            Name "MainMenuMagicAura2D"
            Tags { "LightMode" = "Universal2D" }
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            ENDHLSL
        }

        Pass
        {
            Name "MainMenuMagicAuraForward"
            Tags { "LightMode" = "UniversalForward" }
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            ENDHLSL
        }
    }

    Fallback Off
}
