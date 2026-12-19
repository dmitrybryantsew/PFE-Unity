using System.Collections.Generic;
using PFE.Data.Definitions;
using UnityEngine;

namespace PFE.UI.MainMenu
{
    /// <summary>
    /// Runtime version of the main-menu composition preview.
    /// Rebuilds the imported Flash background from SpriteRenderers and animates it at runtime.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MainMenuBackgroundRenderer : MonoBehaviour
    {
        const int BackgroundLayer = 30;
        const float FlashPPU = 100f;
        const float BackgroundArtWidth = 1920f / FlashPPU; // 19.2 world units (sky & city_scene width)

        // Exact SWF symbol 449/468/423 local constants (verified from assets.swf binary).
        static readonly Vector2 HornInnerGlowLocalPos = new(-0.45f + 0.4f, 4.90f - 4.5f); // SPR 439 pos + SH 438 bounds center
        static readonly Vector2 PistolInnerGlowLocalPos = new(-0.45f, 4.90f);              // SPR 460 pos (SH 459 centered at ~0,0)
        static readonly Vector2 GrozaOverlayLocalPos = new(0f, -76f);                      // SPR 423 d1 SPR 413
        static readonly Vector2 GrozaMaskLocalPos = new(0f, -57f);                         // SPR 423 d5 SPR 413 'maska'
        const float GrozaMaskScaleY = 0.8833f;                                             // SPR 423 d5 matrix sy
        static readonly Vector2 GrozaMaskSizePx = new(383f, 240f * GrozaMaskScaleY);       // SH 412 383x240 scaled
        static readonly Vector2 GrozaCloudBoundsCenterPx = new(400f, 272f);                // SH 415 800x544 center
        static readonly Vector2 GrozaBoltBoundsCenterPx = new(-7.35f, -6.35f);             // SH 417 (-132.4,-136.4,250.1x260.1) center
        const float GrozaBoltScaleY = 0.3915f;                                             // SPR 423 d7 SPR 422 'moln' sy

        // Exact SWF symbol 468 d1 SPR 458 ColorTransform additive green offset (+20/255).
        static readonly Color PistolBodyColorAdd = new(0f, 20f / 255f, 0f, 0f);

        static readonly int ShaderPropKrugTex = Shader.PropertyToID("_KrugTex");
        static readonly int ShaderPropGlowSize = Shader.PropertyToID("_GlowSize");
        static readonly int ShaderPropKrugSize = Shader.PropertyToID("_KrugSize");
        static readonly int ShaderPropKrugScale = Shader.PropertyToID("_KrugScale");
        static readonly int ShaderPropKrugAngleRad = Shader.PropertyToID("_KrugAngleRad");
        static readonly int ShaderPropMaskTex = Shader.PropertyToID("_MaskTex");
        static readonly int ShaderPropMaskBounds = Shader.PropertyToID("_MaskBounds");
        static readonly int ShaderPropUseSoftMask = Shader.PropertyToID("_UseSoftMask");
        static readonly int ShaderPropColorAdd = Shader.PropertyToID("_ColorAdd");

        [Header("Composition")]
        [SerializeField] MainMenuCompositionDefinition composition;

        [Header("Camera Framing")]
        [SerializeField] float cameraZoom = 4f;
        [SerializeField] Vector2 cameraOffset = new(6.4f, -4f);
        [SerializeField] float cameraDepth = -50f;

        [Header("Playback")]
        [SerializeField] bool playAnimation = true;

        GameObject _runtimeRoot;
        Camera _backgroundCamera;

        Material _screenMaterial;
        Material _cloudMaskScreenMaterial;
        Material _hornMagicMaterial;
        Material _pistolMagicMaterial;
        Material _pistolMagic2Material;
        Material _pistolBodyMaterial;

        Sprite _hornInnerGlowSprite;
        Sprite _pistolInnerGlowSprite;
        Sprite _grozaGlowSprite;

        SpriteRenderer _skySR;
        SpriteRenderer _citySR;
        SpriteRenderer _logoSR;
        SpriteRenderer _hornPieceSR;
        SpriteRenderer _earPieceSR;
        SpriteRenderer _displ1SR;
        SpriteRenderer _displ2SR;
        SpriteRenderer _eyeSR;
        SpriteRenderer _hornInnerGlowSR;
        SpriteRenderer _hornMagicGlowSR;
        SpriteRenderer _pistolBodySR;
        SpriteRenderer _pistolInnerGlowSR;
        SpriteRenderer _pistolMagicGlowSR;
        SpriteRenderer _pistolMagic2GlowSR;
        SpriteRenderer _grozaOverlaySR;
        SpriteRenderer _lightningCloudsSR;
        SpriteRenderer _lightningBoltSR;

        readonly List<SpriteRenderer> _hornSparkSRs = new();
        readonly List<SpriteRenderer> _pistolSparkSRs = new();

        Transform _pipkaRoot;
        Transform _pistolGroup;
        Transform _hornGroup;
        Transform _grozaGroup;
        Transform _boltScaleGroup;
        Transform _boltRotateGroup;

        bool _isBuilt;
        bool _paused;
        float _frameAccumulator;
        int _animFrame;
        int _blinkCountdown;
        int _eyeFrameIndex;
        int _lightningCountdown;
        int _lastScreenWidth;
        int _lastScreenHeight;

        public void Configure(MainMenuCompositionDefinition definition)
        {
            if (composition == definition && _isBuilt)
            {
                UpdateCamera();
                return;
            }

            composition = definition;
            if (isActiveAndEnabled)
            {
                Rebuild();
            }
        }

        public void ConfigureFraming(float zoom, Vector2 offset)
        {
            cameraZoom = zoom;
            cameraOffset = offset;
            UpdateCamera();
        }

        /// <summary>
        /// Mirrors Flash <c>MainMenu.animOn</c> (<c>MainMenu.as:409,527,553,758</c>): pause the
        /// background animation while overlay dialogs are open without accumulating catch-up time.
        /// </summary>
        public void SetAnimationPaused(bool paused)
        {
            _paused = paused;
            if (paused)
            {
                _frameAccumulator = 0f;
            }
        }

        void Awake()
        {
            if (composition == null)
            {
                composition = Resources.Load<MainMenuCompositionDefinition>("MainMenu/MainMenuComposition");
            }
        }

        void OnEnable()
        {
            if (!_isBuilt && composition != null)
            {
                Rebuild();
            }
            else
            {
                UpdateCamera();
            }
        }

        void Update()
        {
            if (!_isBuilt || composition == null)
            {
                return;
            }

            if (Screen.width != _lastScreenWidth || Screen.height != _lastScreenHeight)
            {
                UpdateCamera();
            }

            if (!playAnimation || _paused)
            {
                return;
            }

            float frameDuration = 1f / Mathf.Max(1f, composition.frameRate);
            _frameAccumulator += Time.unscaledDeltaTime;

            while (_frameAccumulator >= frameDuration)
            {
                _frameAccumulator -= frameDuration;
                _animFrame++;
                AnimateFrame();
            }
        }

        void OnDestroy()
        {
            Cleanup();
        }

        void Rebuild()
        {
            Cleanup();

            if (composition == null)
            {
                Debug.LogWarning("[MainMenuBackgroundRenderer] No composition assigned.");
                return;
            }

            LoadSupplementalSprites();
            BuildRuntimeScene();
            ResetAnimation();
            UpdateCamera();
            _isBuilt = true;
        }

        void LoadSupplementalSprites()
        {
            _hornInnerGlowSprite = Resources.Load<Sprite>("MainMenu/Sprites/horn_inner_glow");
            _pistolInnerGlowSprite = Resources.Load<Sprite>("MainMenu/Sprites/pistol_inner_glow");
            _grozaGlowSprite = Resources.Load<Sprite>("MainMenu/Sprites/groza_glow");
        }

        void BuildRuntimeScene()
        {
            _runtimeRoot = new GameObject("GeneratedMainMenuBackgroundRuntime");
            _runtimeRoot.transform.SetParent(transform, false);
            _runtimeRoot.transform.localPosition = Vector3.zero;
            _runtimeRoot.transform.localRotation = Quaternion.identity;
            _runtimeRoot.transform.localScale = Vector3.one;

            var cameraObject = new GameObject("MainMenuBackgroundCamera");
            cameraObject.transform.SetParent(_runtimeRoot.transform, false);
            _backgroundCamera = cameraObject.AddComponent<Camera>();
            _backgroundCamera.orthographic = true;
            _backgroundCamera.clearFlags = CameraClearFlags.SolidColor;
            _backgroundCamera.backgroundColor = Color.black;
            _backgroundCamera.cullingMask = 1 << BackgroundLayer;
            _backgroundCamera.nearClipPlane = 0.1f;
            _backgroundCamera.farClipPlane = 100f;
            _backgroundCamera.depth = cameraDepth;

            // Exact SWF visMainMenu (symbol 559) z-order:
            //   d1 Sky -> d2 Groza -> d10 CityScene -> d11 Pipka -> d39 Logo
            _skySR = CreateLayer("Sky", composition.sky, composition.skyPosition, 0);

            BuildGroza();

            _citySR = CreateLayer("CityScene", composition.cityScene, composition.cityScenePosition, 20);

            BuildPipka();

            _logoSR = CreateLayer("Logo", composition.logo, composition.logoPosition, 90);
        }

        void BuildGroza()
        {
            _grozaGroup = CreateGroup("Groza", FlashToUnity(composition.grozaDefaultPos));

            // d1 SPR 413 warm golden storm glow behind the clouds (order 10).
            if (_grozaGlowSprite != null)
            {
                _grozaOverlaySR = CreateChildLayer("GrozaOverlay", _grozaGroup, _grozaGlowSprite,
                    FlashToUnity(GrozaOverlayLocalPos), 10);
                ApplyScreenMaterial(_grozaOverlaySR);
            }

            // d3 SPR 416 'tuchi' clouds: BlendMode.SCREEN + soft alpha mask from d5 SPR 413 'maska' (order 12).
            Vector2 initialCloudCenter = new Vector2(-200f, -200f) + GrozaCloudBoundsCenterPx;
            _lightningCloudsSR = CreateChildLayer("LightningClouds", _grozaGroup, composition.lightningClouds,
                FlashToUnity(initialCloudCenter), 12);
            ApplySoftMaskedCloudMaterial(_lightningCloudsSR);

            // d7 SPR 422 'moln' (scaleY = 0.3915) -> child SPR 421 'moln' (rotates around Flash 0,0) -> SH 417 (normal blend).
            _boltScaleGroup = CreateChildGroup("LightningBoltScale", _grozaGroup,
                FlashToUnity(composition.lightningBoltLocalPos));
            _boltScaleGroup.localScale = new Vector3(1f, GrozaBoltScaleY, 1f);

            _boltRotateGroup = CreateChildGroup("LightningBoltRotate", _boltScaleGroup, Vector3.zero);
            Sprite boltSprite = composition.lightningBoltFrames != null && composition.lightningBoltFrames.Length > 0
                ? composition.lightningBoltFrames[0]
                : null;
            _lightningBoltSR = CreateChildLayer("LightningBolt", _boltRotateGroup, boltSprite,
                FlashToUnity(GrozaBoltBoundsCenterPx), 14);

            if (_grozaGroup != null)
            {
                _grozaGroup.gameObject.SetActive(false);
            }
        }

        void BuildPipka()
        {
            // Exact SWF pipka (symbol 469) child z-order:
            //   d1 Eye -> d6 DisplMane -> d8 HornPiece -> d9 Horn -> d22 DisplTail -> d26 EarPiece -> d27 Pistol
            _pipkaRoot = CreateGroup("Pipka", FlashToUnity(composition.pipkaPosition));

            Sprite eyeSprite = composition.eyeFrames != null && composition.eyeFrames.Length > 0
                ? composition.eyeFrames[0]
                : null;
            _eyeSR = CreateChildLayer("Eye", _pipkaRoot, eyeSprite,
                FlashToUnity(composition.eyeLocalPos), 31);

            _displ1SR = CreateChildLayer("DisplMane", _pipkaRoot, composition.displacementMane,
                FlashToUnity(composition.displacementManeLocalPos), 36);

            _hornPieceSR = CreateChildLayer("HornPiece", _pipkaRoot, composition.hornPiece,
                FlashToUnity(composition.hornPieceLocalPos), 38);

            // d9 SPR 449 'horn'
            _hornGroup = CreateChildGroup("Horn", _pipkaRoot, FlashToUnity(composition.hornLocalPos));
            if (_hornInnerGlowSprite != null)
            {
                _hornInnerGlowSR = CreateChildLayer("HornInnerGlow", _hornGroup, _hornInnerGlowSprite,
                    FlashToUnity(HornInnerGlowLocalPos), 40);
                ApplyScreenMaterial(_hornInnerGlowSR);
            }

            // d3 SPR 445 'magic' (screen container: SH 441 outline * SPR 444 krug multiply at scale 0.58, rot 90 + t*0.67).
            _hornMagicGlowSR = CreateChildLayer("HornMagicGlow", _hornGroup, composition.hornMagicGlow,
                Vector3.zero, 42);
            _hornMagicMaterial = CreateMagicAuraMaterial(
                composition.hornMagicGlow,
                composition.magicKrug,
                composition.hornKrugScale > 0f ? composition.hornKrugScale : 0.58f,
                90f);
            if (_hornMagicGlowSR != null && _hornMagicMaterial != null)
            {
                _hornMagicGlowSR.sharedMaterial = _hornMagicMaterial;
            }

            // d6..d12 SPR 448 horn sparks (blend=screen)
            _hornSparkSRs.Clear();
            if (composition.hornSparkInstances != null)
            {
                Sprite sparkSprite = composition.hornSparkFrames != null && composition.hornSparkFrames.Length > 0
                    ? composition.hornSparkFrames[0]
                    : null;

                for (int i = 0; i < composition.hornSparkInstances.Length; i++)
                {
                    SpriteRenderer spark = CreateChildLayer($"HornSpark_{i}", _hornGroup, sparkSprite,
                        FlashToUnity(composition.hornSparkInstances[i].localPosition), 44 + i);
                    ApplyScreenMaterial(spark);
                    _hornSparkSRs.Add(spark);
                }
            }

            _displ2SR = CreateChildLayer("DisplTail", _pipkaRoot, composition.displacementTail,
                FlashToUnity(composition.displacementTailLocalPos), 52);

            _earPieceSR = CreateChildLayer("EarPiece", _pipkaRoot, composition.earPiece,
                FlashToUnity(composition.earPieceLocalPos), 56);

            // d27 SPR 468 'pistol'
            _pistolGroup = CreateChildGroup("Pistol", _pipkaRoot, FlashToUnity(composition.pistolLocalPos));

            // d1 SPR 458 pistol body with SWF ColorTransform add=[0, +20, 0, 0]
            _pistolBodySR = CreateChildLayer("PistolBody", _pistolGroup, composition.pistolBody,
                Vector3.zero, 60);
            ApplyPistolBodyColorAdd(_pistolBodySR);

            // d3 SPR 460 filtered green inner glow
            if (_pistolInnerGlowSprite != null)
            {
                _pistolInnerGlowSR = CreateChildLayer("PistolInnerGlow", _pistolGroup, _pistolInnerGlowSprite,
                    FlashToUnity(PistolInnerGlowLocalPos), 62);
                ApplyScreenMaterial(_pistolInnerGlowSR);
            }

            // d5 SPR 463 'magic' (screen container: SH 462 outline * krug multiply at scale 1.0, rot t)
            _pistolMagicGlowSR = CreateChildLayer("PistolMagicGlow", _pistolGroup, composition.pistolMagicGlow,
                Vector3.zero, 64);
            _pistolMagicMaterial = CreateMagicAuraMaterial(
                composition.pistolMagicGlow,
                composition.magicKrug,
                1f,
                0f);
            if (_pistolMagicGlowSR != null && _pistolMagicMaterial != null)
            {
                _pistolMagicGlowSR.sharedMaterial = _pistolMagicMaterial;
            }

            // d8 SPR 466 'magic2' (screen container: SH 465 outline * krug multiply at scale 1.0, rot 90 + t*0.67)
            _pistolMagic2GlowSR = CreateChildLayer("PistolMagic2Glow", _pistolGroup, composition.pistolMagic2Glow,
                Vector3.zero, 66);
            _pistolMagic2Material = CreateMagicAuraMaterial(
                composition.pistolMagic2Glow,
                composition.magicKrug,
                1f,
                90f);
            if (_pistolMagic2GlowSR != null && _pistolMagic2Material != null)
            {
                _pistolMagic2GlowSR.sharedMaterial = _pistolMagic2Material;
            }

            // d11..d23 SPR 467 pistol sparks (blend=screen)
            _pistolSparkSRs.Clear();
            if (composition.pistolSparkInstances != null)
            {
                Sprite sparkSprite = composition.pistolSparkFrames != null && composition.pistolSparkFrames.Length > 0
                    ? composition.pistolSparkFrames[0]
                    : null;

                for (int i = 0; i < composition.pistolSparkInstances.Length; i++)
                {
                    SpriteRenderer spark = CreateChildLayer($"PistolSpark_{i}", _pistolGroup, sparkSprite,
                        FlashToUnity(composition.pistolSparkInstances[i].localPosition), 68 + i);
                    ApplyScreenMaterial(spark);
                    _pistolSparkSRs.Add(spark);
                }
            }
        }

        SpriteRenderer CreateLayer(string name, Sprite sprite, Vector2 flashPos, int sortOrder)
        {
            var layerObject = new GameObject(name);
            layerObject.layer = BackgroundLayer;
            layerObject.transform.SetParent(_runtimeRoot.transform, false);
            layerObject.transform.localPosition = FlashToUnity(flashPos);

            var renderer = layerObject.AddComponent<SpriteRenderer>();
            renderer.sprite = sprite;
            renderer.sortingOrder = sortOrder;
            return renderer;
        }

        Transform CreateGroup(string name, Vector3 localPosition)
        {
            var groupObject = new GameObject(name);
            groupObject.layer = BackgroundLayer;
            groupObject.transform.SetParent(_runtimeRoot.transform, false);
            groupObject.transform.localPosition = localPosition;
            return groupObject.transform;
        }

        Transform CreateChildGroup(string name, Transform parent, Vector3 localPosition)
        {
            var groupObject = new GameObject(name);
            groupObject.layer = BackgroundLayer;
            groupObject.transform.SetParent(parent, false);
            groupObject.transform.localPosition = localPosition;
            return groupObject.transform;
        }

        SpriteRenderer CreateChildLayer(string name, Transform parent, Sprite sprite, Vector3 localPosition, int sortOrder)
        {
            var layerObject = new GameObject(name);
            layerObject.layer = BackgroundLayer;
            layerObject.transform.SetParent(parent, false);
            layerObject.transform.localPosition = localPosition;

            var renderer = layerObject.AddComponent<SpriteRenderer>();
            renderer.sprite = sprite;
            renderer.sortingOrder = sortOrder;
            return renderer;
        }

        void UpdateCamera()
        {
            if (_backgroundCamera == null)
            {
                return;
            }

            _lastScreenWidth = Screen.width;
            _lastScreenHeight = Screen.height;

            _backgroundCamera.orthographicSize = cameraZoom;

            // On 16:10 (1280x800), cameraOffset.x = 6.4 matches the Flash stage (0..1280) 1:1.
            // On wider displays (16:9, 21:9), clamp camera X inside the 1920px background art so
            // no black bar appears on the left while preserving minimal horizontal drift.
            float aspect = Screen.height > 0 ? (float)Screen.width / Screen.height : 1.6f;
            float visibleHalfWidth = cameraZoom * aspect;
            float clampedX = visibleHalfWidth < BackgroundArtWidth * 0.5f
                ? Mathf.Clamp(cameraOffset.x, visibleHalfWidth, BackgroundArtWidth - visibleHalfWidth)
                : BackgroundArtWidth * 0.5f;

            _backgroundCamera.transform.localPosition = new Vector3(clampedX, cameraOffset.y, -10f);
        }

        static Vector3 FlashToUnity(Vector2 flashPosition)
        {
            return new Vector3(flashPosition.x / FlashPPU, -flashPosition.y / FlashPPU, 0f);
        }

        static Shader LoadMenuShader(string resourcePath, string shaderName)
        {
            Shader shader = Resources.Load<Shader>(resourcePath);
            if (shader != null)
            {
                return shader;
            }

            return Shader.Find(shaderName);
        }

        void ApplyScreenMaterial(SpriteRenderer spriteRenderer)
        {
            if (spriteRenderer == null)
            {
                return;
            }

            Material mat = GetScreenMaterial();
            if (mat != null)
            {
                spriteRenderer.sharedMaterial = mat;
            }
        }

        Material GetScreenMaterial()
        {
            if (_screenMaterial != null)
            {
                return _screenMaterial;
            }

            Shader shader = LoadMenuShader("MainMenu/Shaders/PFE_MainMenuScreen", "PFE/MainMenu/Screen");
            if (shader == null)
            {
                Debug.LogError("[MainMenuBackgroundRenderer] Missing PFE/MainMenu/Screen shader.");
                return null;
            }

            _screenMaterial = new Material(shader);
            _screenMaterial.SetFloat(ShaderPropUseSoftMask, 0f);
            return _screenMaterial;
        }

        void ApplySoftMaskedCloudMaterial(SpriteRenderer spriteRenderer)
        {
            if (spriteRenderer == null)
            {
                return;
            }

            Shader shader = LoadMenuShader("MainMenu/Shaders/PFE_MainMenuScreen", "PFE/MainMenu/Screen");
            if (shader == null)
            {
                return;
            }

            _cloudMaskScreenMaterial = new Material(shader);
            if (_grozaGlowSprite != null && _grozaGlowSprite.texture != null)
            {
                _cloudMaskScreenMaterial.SetTexture(ShaderPropMaskTex, _grozaGlowSprite.texture);
                _cloudMaskScreenMaterial.SetFloat(ShaderPropUseSoftMask, 1f);
            }
            else
            {
                _cloudMaskScreenMaterial.SetFloat(ShaderPropUseSoftMask, 0f);
            }

            spriteRenderer.sharedMaterial = _cloudMaskScreenMaterial;
        }

        void UpdateCloudSoftMaskBounds()
        {
            if (_cloudMaskScreenMaterial == null || _grozaGroup == null || _grozaGlowSprite == null)
            {
                return;
            }

            Vector3 localCenter = FlashToUnity(GrozaMaskLocalPos);
            Vector2 localHalf = new(GrozaMaskSizePx.x * 0.5f / FlashPPU, GrozaMaskSizePx.y * 0.5f / FlashPPU);

            Vector3 worldMin = _grozaGroup.TransformPoint(new Vector3(localCenter.x - localHalf.x, localCenter.y - localHalf.y, 0f));
            Vector3 worldMax = _grozaGroup.TransformPoint(new Vector3(localCenter.x + localHalf.x, localCenter.y + localHalf.y, 0f));

            float width = Mathf.Max(0.0001f, worldMax.x - worldMin.x);
            float height = Mathf.Max(0.0001f, worldMax.y - worldMin.y);
            _cloudMaskScreenMaterial.SetVector(ShaderPropMaskBounds, new Vector4(worldMin.x, worldMin.y, 1f / width, 1f / height));
        }

        Material CreateMagicAuraMaterial(Sprite glowSprite, Sprite krugSprite, float krugScale, float initialAngleDeg)
        {
            Shader shader = LoadMenuShader("MainMenu/Shaders/PFE_MainMenuMagicAura", "PFE/MainMenu/MagicAura");
            if (shader == null)
            {
                Debug.LogError("[MainMenuBackgroundRenderer] Missing PFE/MainMenu/MagicAura shader.");
                return null;
            }

            var mat = new Material(shader);
            if (krugSprite != null && krugSprite.texture != null)
            {
                mat.SetTexture(ShaderPropKrugTex, krugSprite.texture);
                mat.SetFloat(ShaderPropKrugSize, krugSprite.rect.width);
            }
            else
            {
                mat.SetFloat(ShaderPropKrugSize, 200f);
            }

            mat.SetFloat(ShaderPropGlowSize, glowSprite != null ? glowSprite.rect.width : 220f);
            mat.SetFloat(ShaderPropKrugScale, Mathf.Max(0.01f, krugScale));
            mat.SetFloat(ShaderPropKrugAngleRad, initialAngleDeg * Mathf.Deg2Rad);
            return mat;
        }

        void ApplyPistolBodyColorAdd(SpriteRenderer spriteRenderer)
        {
            if (spriteRenderer == null)
            {
                return;
            }

            Shader shader = LoadMenuShader("MainMenu/Shaders/PFE_MainMenuColorAdd", "PFE/MainMenu/ColorAdd");
            if (shader == null)
            {
                return;
            }

            _pistolBodyMaterial = new Material(shader);
            _pistolBodyMaterial.SetColor(ShaderPropColorAdd, PistolBodyColorAdd);
            spriteRenderer.sharedMaterial = _pistolBodyMaterial;
        }

        void ResetAnimation()
        {
            _frameAccumulator = 0f;
            _animFrame = 0;
            _eyeFrameIndex = 0;
            // Displ.as:48,50 — first blink at frame 60, first lightning at frame 120.
            _blinkCountdown = 60;
            _lightningCountdown = 120;
        }

        void AnimateFrame()
        {
            if (composition == null)
            {
                return;
            }

            // Displ.as:99-104 — 5-frame blink plays 1 frame per 30 Hz tick.
            _blinkCountdown--;
            if (_blinkCountdown <= 0 && _eyeFrameIndex == 0)
            {
                _eyeFrameIndex = 1;
                _blinkCountdown = Mathf.FloorToInt(Random.value * 110f + 60f);
            }
            else if (_eyeFrameIndex > 0)
            {
                _eyeFrameIndex++;
                int totalEyeFrames = composition.eyeFrames != null ? composition.eyeFrames.Length : 5;
                if (_eyeFrameIndex >= totalEyeFrames)
                {
                    _eyeFrameIndex = 0;
                }
            }

            if (_eyeSR != null && composition.eyeFrames != null && _eyeFrameIndex < composition.eyeFrames.Length)
            {
                _eyeSR.sprite = composition.eyeFrames[_eyeFrameIndex];
            }

            float timeSeconds = _animFrame / Mathf.Max(1f, composition.frameRate);

            if (_displ1SR != null)
            {
                float baseX = composition.displacementManeLocalPos.x / FlashPPU;
                float baseY = -composition.displacementManeLocalPos.y / FlashPPU;
                float wobbleX = (Mathf.Sin(timeSeconds * 1.0f) * 0.2f + Mathf.Sin(timeSeconds * 1.7f) * 0.25f) * 10f / FlashPPU;
                float wobbleY = (Mathf.Sin(timeSeconds * 0.8f + 1.5f) * 0.1f + Mathf.Cos(timeSeconds * 1.3f) * 0.2f) * 10f / FlashPPU;
                _displ1SR.transform.localPosition = new Vector3(baseX + wobbleX, baseY + wobbleY, 0f);
            }

            if (_displ2SR != null)
            {
                float baseX = composition.displacementTailLocalPos.x / FlashPPU;
                float baseY = -composition.displacementTailLocalPos.y / FlashPPU;
                float wobbleY = (Mathf.Sin(timeSeconds * 1.0f) * 0.1f + Mathf.Sin(timeSeconds * 1.5f) * 0.15f) * 1f / FlashPPU;
                _displ2SR.transform.localPosition = new Vector3(baseX, baseY + wobbleY, 0f);
            }

            if (_pistolGroup != null)
            {
                float baseX = composition.pistolLocalPos.x / FlashPPU;
                float baseY = -composition.pistolLocalPos.y / FlashPPU;
                float bobX = Mathf.Sin(_animFrame / composition.pistolBobSpeed) * composition.pistolBobAmplitudeX / FlashPPU;
                float bobY = (Mathf.Cos(_animFrame / composition.pistolBobSpeed) - 1f) * composition.pistolBobAmplitudeY / FlashPPU;
                _pistolGroup.localPosition = new Vector3(baseX + bobX, baseY + bobY, 0f);
            }

            // Displ.as:129-131 — rotate krug plasma inside each screen-blended magic aura shader.
            float rotation1Rad = (_animFrame * composition.magicRotSpeed1) * Mathf.Deg2Rad;
            float rotation2Rad = (90f + _animFrame * composition.magicRotSpeed2) * Mathf.Deg2Rad;

            if (_hornMagicMaterial != null)
            {
                _hornMagicMaterial.SetFloat(ShaderPropKrugAngleRad, rotation2Rad);
            }

            if (_pistolMagicMaterial != null)
            {
                _pistolMagicMaterial.SetFloat(ShaderPropKrugAngleRad, rotation1Rad);
            }

            if (_pistolMagic2Material != null)
            {
                _pistolMagic2Material.SetFloat(ShaderPropKrugAngleRad, rotation2Rad);
            }

            // All SWF spark MovieClips start at frame 0 in sync and loop at 30 fps.
            if (composition.hornSparkFrames != null && composition.hornSparkFrames.Length > 0)
            {
                int frame = _animFrame % composition.hornSparkFrames.Length;
                Sprite hornSpark = composition.hornSparkFrames[frame];
                for (int i = 0; i < _hornSparkSRs.Count; i++)
                {
                    if (_hornSparkSRs[i] != null)
                    {
                        _hornSparkSRs[i].sprite = hornSpark;
                    }
                }
            }

            if (composition.pistolSparkFrames != null && composition.pistolSparkFrames.Length > 0)
            {
                int frame = _animFrame % composition.pistolSparkFrames.Length;
                Sprite pistolSpark = composition.pistolSparkFrames[frame];
                for (int i = 0; i < _pistolSparkSRs.Count; i++)
                {
                    if (_pistolSparkSRs[i] != null)
                    {
                        _pistolSparkSRs[i].sprite = pistolSpark;
                    }
                }
            }

            UpdateLightning();
        }

        void UpdateLightning()
        {
            _lightningCountdown--;

            if (_lightningCountdown == 0)
            {
                if (_grozaGroup != null)
                {
                    float flashX = Random.value * composition.lightningSpawnWidth;
                    float flashY = Random.value * composition.lightningSpawnHeight;
                    float scale = 1f - flashY / 800f;

                    _grozaGroup.localPosition = new Vector3(flashX / FlashPPU, -flashY / FlashPPU, 0f);
                    _grozaGroup.localScale = Vector3.one * scale;
                    _grozaGroup.gameObject.SetActive(true);

                    // Displ.as:144-145 — tuchi registration point + SH 415 bounds center (400, 272).
                    if (_lightningCloudsSR != null)
                    {
                        Vector2 tuchiOrigin = new(-200f - Random.value * 400f, -200f - Random.value * 300f);
                        _lightningCloudsSR.transform.localPosition = FlashToUnity(tuchiOrigin + GrozaCloudBoundsCenterPx);
                    }

                    UpdateCloudSoftMaskBounds();

                    // Displ.as:140-141 — rotate inner moln.moln around Flash (0,0) inside 0.3915 Y-scaled parent.
                    if (_boltRotateGroup != null)
                    {
                        _boltRotateGroup.localRotation = Quaternion.Euler(0f, 0f, -Random.value * 360f);
                    }

                    if (_lightningBoltSR != null && composition.lightningBoltFrames != null && composition.lightningBoltFrames.Length > 0)
                    {
                        int boltFrame = Random.Range(0, composition.lightningBoltFrames.Length);
                        _lightningBoltSR.sprite = composition.lightningBoltFrames[boltFrame];
                    }

                    SetGroupAlpha(_grozaOverlaySR, 1f);
                    SetGroupAlpha(_lightningCloudsSR, 1f);
                    SetGroupAlpha(_lightningBoltSR, 1f);
                }
            }
            else if (_lightningCountdown < 0)
            {
                float alpha = Mathf.Clamp01(Random.value * 0.5f + _lightningCountdown / 12f + 0.7f);

                SetGroupAlpha(_grozaOverlaySR, alpha);
                SetGroupAlpha(_lightningCloudsSR, alpha);
                SetGroupAlpha(_lightningBoltSR, alpha);

                if (_lightningCountdown < -6 && Random.value < 0.1f)
                {
                    _lightningCountdown = -100;
                }
            }

            if (_lightningCountdown < -composition.lightningBurstFrames)
            {
                _lightningCountdown = Mathf.FloorToInt(Random.value * 200f + 100f);
                if (_grozaGroup != null)
                {
                    _grozaGroup.gameObject.SetActive(false);
                }
            }
        }

        static void SetGroupAlpha(SpriteRenderer spriteRenderer, float alpha)
        {
            if (spriteRenderer == null)
            {
                return;
            }

            Color color = spriteRenderer.color;
            color.a = Mathf.Clamp01(alpha);
            spriteRenderer.color = color;
        }

        static void DestroyMaterial(ref Material mat)
        {
            if (mat != null)
            {
                Destroy(mat);
                mat = null;
            }
        }

        void Cleanup()
        {
            _isBuilt = false;
            _hornSparkSRs.Clear();
            _pistolSparkSRs.Clear();

            if (_runtimeRoot != null)
            {
                Destroy(_runtimeRoot);
                _runtimeRoot = null;
            }

            DestroyMaterial(ref _screenMaterial);
            DestroyMaterial(ref _cloudMaskScreenMaterial);
            DestroyMaterial(ref _hornMagicMaterial);
            DestroyMaterial(ref _pistolMagicMaterial);
            DestroyMaterial(ref _pistolMagic2Material);
            DestroyMaterial(ref _pistolBodyMaterial);

            _backgroundCamera = null;
            _pipkaRoot = null;
            _pistolGroup = null;
            _hornGroup = null;
            _grozaGroup = null;
            _boltScaleGroup = null;
            _boltRotateGroup = null;
            _skySR = null;
            _citySR = null;
            _logoSR = null;
            _hornPieceSR = null;
            _earPieceSR = null;
            _displ1SR = null;
            _displ2SR = null;
            _eyeSR = null;
            _hornInnerGlowSR = null;
            _hornMagicGlowSR = null;
            _pistolBodySR = null;
            _pistolInnerGlowSR = null;
            _pistolMagicGlowSR = null;
            _pistolMagic2GlowSR = null;
            _grozaOverlaySR = null;
            _lightningCloudsSR = null;
            _lightningBoltSR = null;
        }
    }
}
