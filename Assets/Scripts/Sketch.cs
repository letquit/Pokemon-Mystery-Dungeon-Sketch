// Adapted from Daniel Ilett's Sketch effect. See Assets/SketchTutorial-LICENSE.txt.
namespace Sketch
{
    using UnityEngine;
    using UnityEngine.Experimental.Rendering;
    using UnityEngine.Rendering;
    using UnityEngine.Rendering.RenderGraphModule;
    using UnityEngine.Rendering.Universal;

    [DisallowMultipleRendererFeature("Sketch")]
    public class Sketch : ScriptableRendererFeature
    {
        [SerializeField] private Shader sketchShader;
        private Material material;
        private SketchRenderPass sketchPass;

        public override void Create()
        {
            CoreUtils.Destroy(material);
            if (sketchShader == null)
                sketchShader = Shader.Find("DanielIlett/Sketch");
            if (sketchShader == null || !sketchShader.isSupported)
                return;
            material = CoreUtils.CreateEngineMaterial(sketchShader);
            sketchPass = new SketchRenderPass(material);
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (sketchPass == null || material == null || renderingData.cameraData.isPreviewCamera
                || renderingData.cameraData.camera.cameraType == CameraType.Reflection
                || renderingData.cameraData.renderType == CameraRenderType.Overlay)
                return;
            var settings = VolumeManager.instance.stack.GetComponent<SketchSettings>();
            // Screen Space Shadows only publishes its texture when a shadowed main light exists.
            if (settings != null && settings.IsActive() && renderingData.lightData.mainLightIndex >= 0
                && renderingData.shadowData.supportsMainLightShadows)
                renderer.EnqueuePass(sketchPass);
        }

        protected override void Dispose(bool disposing)
        {
            CoreUtils.Destroy(material);
            material = null;
            sketchPass = null;
        }

        private sealed class SketchRenderPass : ScriptableRenderPass
        {
            private static readonly int ScreenShadows = Shader.PropertyToID("_ScreenSpaceShadowmapTexture");
            private static readonly int SketchShadows = Shader.PropertyToID("_SketchShadowmapTexture");
            private readonly Material material;

            private class PassData
            {
                public TextureHandle source;
                public Material material;
                public int shaderPass;
                public Texture pattern;
                public Color color;
                public Vector2 tiling;
                public Vector2 thresholds;
                public bool crossHatching;
                public int kernelSize;
                public int stepSize;
                public float depthSensitivity;
                public Vector4 texelSize;
            }

            public SketchRenderPass(Material material)
            {
                this.material = material;
                profilingSampler = new ProfilingSampler("Sketch");
                renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing;
                requiresIntermediateTexture = true;
                ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Normal);
            }

            public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
            {
                var resources = frameData.Get<UniversalResourceData>();
                var camera = frameData.Get<UniversalCameraData>();
                var settings = VolumeManager.instance.stack.GetComponent<SketchSettings>();
                if (resources.isActiveTargetBackBuffer || settings == null || !settings.IsActive())
                    return;

                var descriptor = camera.cameraTargetDescriptor;
                descriptor.msaaSamples = 1;
                descriptor.depthStencilFormat = GraphicsFormat.None;
                var output = UniversalRenderer.CreateRenderGraphTexture(graph, descriptor, "Sketch Color", false);
                descriptor.graphicsFormat = SystemInfo.IsFormatSupported(GraphicsFormat.R8_UNorm, GraphicsFormatUsage.Render)
                    ? GraphicsFormat.R8_UNorm : GraphicsFormat.R8G8B8A8_UNorm;
                var shadows = UniversalRenderer.CreateRenderGraphTexture(graph, descriptor, "Sketch Shadows", false);
                bool blur = settings.blurAmount.value > settings.blurStepSize.value * 2;
                AddPass(graph, resources, settings, "Sketch Copy Shadows", resources.activeColorTexture,
                    shadows, 3, descriptor, readScreenShadows: true, publishShadows: !blur);
                if (blur)
                {
                    var horizontal = UniversalRenderer.CreateRenderGraphTexture(graph, descriptor, "Sketch Horizontal", false);
                    var blurred = UniversalRenderer.CreateRenderGraphTexture(graph, descriptor, "Sketch Blurred", false);
                    AddPass(graph, resources, settings, "Sketch Horizontal Blur", shadows, horizontal, 1, descriptor);
                    AddPass(graph, resources, settings, "Sketch Vertical Blur", horizontal, blurred, 2, descriptor,
                        publishShadows: true);
                }
                AddPass(graph, resources, settings, "Sketch Composite", resources.activeColorTexture,
                    output, 0, descriptor, readSketchShadows: true);
                resources.cameraColor = output;
            }

            private void AddPass(RenderGraph graph, UniversalResourceData resources, SketchSettings settings,
                string passName, TextureHandle source, TextureHandle destination, int shaderPass,
                RenderTextureDescriptor descriptor, bool readScreenShadows = false,
                bool publishShadows = false, bool readSketchShadows = false)
            {
                using var builder = graph.AddRasterRenderPass<PassData>(passName, out var data, profilingSampler);
                data.source = source;
                data.material = material;
                data.shaderPass = shaderPass;
                data.pattern = settings.sketchTexture.value;
                data.color = settings.sketchColor.value;
                data.tiling = settings.sketchTiling.value;
                data.thresholds = settings.sketchThresholds.value;
                data.crossHatching = settings.crossHatching.value;
                data.kernelSize = Mathf.Max(3, settings.blurAmount.value);
                data.stepSize = Mathf.Max(1, settings.blurStepSize.value);
                data.depthSensitivity = settings.extendDepthSensitivity.value;
                data.texelSize = new Vector4(1f / descriptor.width, 1f / descriptor.height,
                    descriptor.width, descriptor.height);
                builder.UseTexture(source, AccessFlags.Read);
                if (readScreenShadows)
                    builder.UseGlobalTexture(ScreenShadows);
                if (shaderPass <= 2)
                    builder.UseTexture(resources.cameraDepthTexture, AccessFlags.Read);
                if (shaderPass == 0)
                    builder.UseTexture(resources.cameraNormalsTexture, AccessFlags.Read);
                if (readSketchShadows)
                    builder.UseGlobalTexture(SketchShadows);
                builder.SetRenderAttachment(destination, 0, AccessFlags.WriteAll);
                if (publishShadows)
                    builder.SetGlobalTextureAfterPass(destination, SketchShadows);
                builder.SetRenderFunc(static (PassData data, RasterGraphContext context) =>
                {
                    var mat = data.material;
                    mat.SetTexture("_SketchTexture", data.pattern);
                    mat.SetColor("_SketchColor", data.color);
                    mat.SetVector("_SketchTiling", data.tiling);
                    mat.SetVector("_SketchThresholds", data.thresholds);
                    mat.SetFloat("_CrossHatching", data.crossHatching ? 1 : 0);
                    mat.SetInt("_KernelSize", data.kernelSize);
                    mat.SetInt("_BlurStepSize", data.stepSize);
                    mat.SetFloat("_Spread", data.kernelSize / 6f);
                    mat.SetFloat("_DepthSensitivity", data.depthSensitivity);
                    mat.SetVector("_SketchTexelSize", data.texelSize);
                    Blitter.BlitTexture(context.cmd, data.source, new Vector4(1, 1, 0, 0), mat, data.shaderPass);
                });
            }
        }
    }
}
