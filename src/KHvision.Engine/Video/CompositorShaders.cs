using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;

namespace KHvision.Engine.Video;

/// <summary>
/// Parametri del Pixel Shader Compositor allineati a 16 byte (11 x float4 = 176 byte).
/// Include rettangoli aspect-fit separati per SourceA/SourceB, layer PiP/LIS hardware, DSK/Timer, Captions e FTB.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct CompositorConstantBuffer
{
    public float MixFactor;
    public float FtbAmount;
    public float SyncCursorPos;
    public float SourceAIsTestBars;

    public float SourceBIsTestBars;
    public float DownscaleFilter;
    public float InvTargetWidth;
    public float InvTargetHeight;

    // Rettangolo normalizzato [0..1] in cui mappare il canvas 16:9 sull'output (letterbox/pillarbox)
    public float ContentLeft;
    public float ContentTop;
    public float ContentWidth;
    public float ContentHeight;

    // Rettangolo aspect-fit di SourceA dentro il canvas
    public float SourceALeft;
    public float SourceATop;
    public float SourceAWidth;
    public float SourceAHeight;

    // Rettangolo aspect-fit di SourceB dentro il canvas
    public float SourceBLeft;
    public float SourceBTop;
    public float SourceBWidth;
    public float SourceBHeight;

    // Specchiatura orizzontale GPU + opacità DSK / Timer
    public float SourceAFlipH;
    public float SourceBFlipH;
    public float DskOpacity;
    public float TimerOverlayOpacity;

    // Layer Picture-in-Picture (PiP / LIS) hardware tra PGM e DSK
    public float PipLeft;
    public float PipTop;
    public float PipWidth;
    public float PipHeight;

    public float PipCropLeft;
    public float PipCropRight;
    public float PipCropTop;
    public float PipCropBottom;

    public float PipBorderR;
    public float PipBorderG;
    public float PipBorderB;
    public float PipOpacity;

    public float PipBorderNormX;
    public float PipBorderNormY;
    public float PipFlipH;
    public float PipIsTestBars;

    // Layer Offline Live Captions premultiplied alpha sopra DSK/PiP e sotto FTB
    public float CaptionOpacity;
    public float CaptionReserved1;
    public float CaptionReserved2;
    public float CaptionReserved3;
}

/// <summary>
/// Compila a runtime gli shader HLSL embedded (Vertex fullscreen triangle + Pixel Compositor & Present).
/// </summary>
internal static class CompositorShaders
{
    private const string HlslSource = """
        Texture2D SourceA : register(t0);
        Texture2D SourceB : register(t1);
        Texture2D DskOverlay : register(t2);
        Texture2D TimerOverlay : register(t3);
        Texture2D PipSource : register(t4);
        Texture2D CaptionOverlay : register(t5);
        SamplerState LinearSampler : register(s0);

        cbuffer CompositorParams : register(b0)
        {
            float MixFactor;
            float FtbAmount;
            float SyncCursorPos;
            float SourceAIsTestBars;

            float SourceBIsTestBars;
            float DownscaleFilter;
            float InvTargetWidth;
            float InvTargetHeight;

            float4 ContentRect; // x=left, y=top, z=width, w=height
            float4 SourceARect; // x=left, y=top, z=width, w=height
            float4 SourceBRect; // x=left, y=top, z=width, w=height
            float4 SourceFlags; // x=SourceAFlipH, y=SourceBFlipH, z=DskOpacity, w=TimerOverlayOpacity

            float4 PipRect;             // x=left, y=top, z=width, w=height
            float4 PipCrop;             // x=cropLeft, y=cropRight, z=cropTop, w=cropBottom
            float4 PipBorderAndOpacity; // x=borderR, y=borderG, z=borderB, w=pipOpacity
            float4 PipParams;           // x=borderNormX, y=borderNormY, z=pipFlipH, w=pipIsTestBars
            float4 CaptionParams;       // x=captionOpacity, yzw=reserved
        };

        struct VSOut
        {
            float4 Pos : SV_POSITION;
            float2 UV  : TEXCOORD0;
        };

        // Fullscreen triangle senza vertex buffer (3 vertici da SV_VertexID)
        VSOut VSMain(uint vertexId : SV_VertexID)
        {
            VSOut output;
            float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
            output.UV = uv;
            output.Pos = float4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, 0.0f, 1.0f);
            return output;
        }

        float3 ApplyTestBarsSyncCursor(float3 color, float2 uv)
        {
            // Pista calibrata nella fascia inferiore di TEST BARS (x: 0.125..0.875, y: 0.9055..0.9388)
            if (uv.x >= 0.125f && uv.x <= 0.875f && uv.y >= 0.9055f && uv.y <= 0.9388f)
            {
                float trackU = (uv.x - 0.125f) / 0.75f;
                float dist = abs(trackU - SyncCursorPos);

                float halfWidth = 0.013f;
                float cursorMask = 1.0f - smoothstep(halfWidth - 0.002f, halfWidth + 0.002f, dist);
                float glowMask = exp(-dist * 24.0f) * 0.22f;

                color = lerp(color, float3(0.95f, 0.96f, 0.98f), saturate(cursorMask + glowMask));
            }
            return color;
        }

        float3 SampleWithAspectRect(Texture2D tex, float2 uv, float4 rect, float isTestBars, float flipH)
        {
            if (uv.x < rect.x || uv.x > rect.x + rect.z ||
                uv.y < rect.y || uv.y > rect.y + rect.w)
            {
                return float3(0.0f, 0.0f, 0.0f);
            }

            float2 sampleUv = float2(
                (uv.x - rect.x) / max(rect.z, 0.0001f),
                (uv.y - rect.y) / max(rect.w, 0.0001f));

            if (flipH > 0.5f)
            {
                sampleUv.x = 1.0f - sampleUv.x;
            }

            float3 col = tex.Sample(LinearSampler, sampleUv).rgb;
            if (isTestBars > 0.5f)
            {
                col = ApplyTestBarsSyncCursor(col, sampleUv);
            }

            return col;
        }

        // Passaggio principale di compositing broadcast:
        // 1. Base PGM: CUT / FADE sorgenti video (aspect-fit + FlipH GPU + sync cursor)
        // 2. Layer PiP / LIS hardware (crop UV aspect-preserving, bordo, alpha fade indipendente da CUT/FADE)
        // 3. Layer DSK GPU (premultiplied alpha sopra PiP) + eventuale Timer Program
        // 4. Layer Live Captions GPU (premultiplied alpha sopra DSK/PiP, indipendente da CUT/FADE/DSK)
        // 5. Layer FTB (Fade to Black) applicato SOPRA TUTTO fino al nero assoluto #000000
        float4 PSCompose(VSOut input) : SV_TARGET
        {
            float2 uv = input.UV;

            float3 colA = SampleWithAspectRect(SourceA, uv, SourceARect, SourceAIsTestBars, SourceFlags.x);
            float3 colB = SampleWithAspectRect(SourceB, uv, SourceBRect, SourceBIsTestBars, SourceFlags.y);

            float3 mixed = lerp(colA, colB, saturate(MixFactor));

            float pipOpacity = saturate(PipBorderAndOpacity.w);
            if (pipOpacity > 0.0005f &&
                uv.x >= PipRect.x && uv.x <= PipRect.x + PipRect.z &&
                uv.y >= PipRect.y && uv.y <= PipRect.y + PipRect.w)
            {
                float distLeft   = uv.x - PipRect.x;
                float distRight  = (PipRect.x + PipRect.z) - uv.x;
                float distTop    = uv.y - PipRect.y;
                float distBottom = (PipRect.y + PipRect.w) - uv.y;

                float bx = PipParams.x;
                float by = PipParams.y;
                bool isBorder = (bx > 0.00001f && (distLeft < bx || distRight < bx)) ||
                                (by > 0.00001f && (distTop < by || distBottom < by));

                float3 pipCol;
                if (isBorder)
                {
                    pipCol = PipBorderAndOpacity.rgb;
                }
                else
                {
                    float innerW = max(PipRect.z - 2.0f * bx, 0.0001f);
                    float innerH = max(PipRect.w - 2.0f * by, 0.0001f);
                    float localU = saturate((uv.x - (PipRect.x + bx)) / innerW);
                    float localV = saturate((uv.y - (PipRect.y + by)) / innerH);

                    float cropSpanU = max(1.0f - PipCrop.x - PipCrop.y, 0.05f);
                    float cropSpanV = max(1.0f - PipCrop.z - PipCrop.w, 0.05f);

                    float sampleU = PipCrop.x + localU * cropSpanU;
                    float sampleV = PipCrop.z + localV * cropSpanV;

                    if (PipParams.z > 0.5f)
                    {
                        sampleU = 1.0f - sampleU;
                    }

                    pipCol = PipSource.SampleLevel(LinearSampler, float2(sampleU, sampleV), 0.0f).rgb;
                    if (PipParams.w > 0.5f)
                    {
                        pipCol = ApplyTestBarsSyncCursor(pipCol, float2(sampleU, sampleV));
                    }
                }

                mixed = lerp(mixed, pipCol, pipOpacity);
            }

            float dskFade = saturate(SourceFlags.z);
            if (dskFade > 0.0005f)
            {
                float4 dsk = DskOverlay.Sample(LinearSampler, uv);
                mixed = dsk.rgb * dskFade + mixed * (1.0f - saturate(dsk.a * dskFade));
            }

            float timerFade = saturate(SourceFlags.w);
            if (timerFade > 0.0005f)
            {
                float4 tmr = TimerOverlay.Sample(LinearSampler, uv);
                mixed = tmr.rgb * timerFade + mixed * (1.0f - saturate(tmr.a * timerFade));
            }

            float captionFade = saturate(CaptionParams.x);
            if (captionFade > 0.0005f)
            {
                float4 cap = CaptionOverlay.Sample(LinearSampler, uv);
                mixed = cap.rgb * captionFade + mixed * (1.0f - saturate(cap.a * captionFade));
            }

            mixed *= (1.0f - saturate(FtbAmount));

            return float4(mixed, 1.0f);
        }

        // Passaggio di presentazione su SwapChain (aspect-ratio 16:9 letterbox/pillarbox)
        // oppure downscale nitido 4-tap per anteprime UI 640x360
        float4 PSPresent(VSOut input) : SV_TARGET
        {
            float2 uv = input.UV;

            if (uv.x < ContentRect.x || uv.x > ContentRect.x + ContentRect.z ||
                uv.y < ContentRect.y || uv.y > ContentRect.y + ContentRect.w)
            {
                return float4(0.0f, 0.0f, 0.0f, 1.0f);
            }

            float2 sampleUv = float2(
                (uv.x - ContentRect.x) / max(ContentRect.z, 0.0001f),
                (uv.y - ContentRect.y) / max(ContentRect.w, 0.0001f));

            if (DownscaleFilter > 0.5f)
            {
                float2 d = float2(InvTargetWidth * 0.35f, InvTargetHeight * 0.35f);
                float3 c =
                    SourceA.Sample(LinearSampler, sampleUv + float2(-d.x, -d.y)).rgb +
                    SourceA.Sample(LinearSampler, sampleUv + float2( d.x, -d.y)).rgb +
                    SourceA.Sample(LinearSampler, sampleUv + float2(-d.x,  d.y)).rgb +
                    SourceA.Sample(LinearSampler, sampleUv + float2( d.x,  d.y)).rgb;
                return float4(c * 0.25f, 1.0f);
            }

            return float4(SourceA.Sample(LinearSampler, sampleUv).rgb, 1.0f);
        }
        """;

    public static (ID3D11VertexShader VertexShader, ID3D11PixelShader ComposeShader, ID3D11PixelShader PresentShader)
        CompileAll(ID3D11Device device)
    {
        var vsBytecode = Compiler.Compile(HlslSource, "VSMain", "Compositor.hlsl", "vs_5_0");
        var psComposeBytecode = Compiler.Compile(HlslSource, "PSCompose", "Compositor.hlsl", "ps_5_0");
        var psPresentBytecode = Compiler.Compile(HlslSource, "PSPresent", "Compositor.hlsl", "ps_5_0");

        var vs = device.CreateVertexShader(vsBytecode.Span);
        var psCompose = device.CreatePixelShader(psComposeBytecode.Span);
        var psPresent = device.CreatePixelShader(psPresentBytecode.Span);

        return (vs, psCompose, psPresent);
    }
}
