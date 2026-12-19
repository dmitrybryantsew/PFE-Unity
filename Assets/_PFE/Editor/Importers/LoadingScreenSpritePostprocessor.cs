using UnityEditor;

namespace PFE.Editor.Importers
{
    /// <summary>
    /// Ensures the loading-screen PNGs extracted from <c>DLC/pfeUI.swf</c> under
    /// <c>Assets/_PFE/Art/Resources/UI/LoadingScreen/</c> always import as crisp Single Sprites
    /// without mipmaps so <c>Resources.Load&lt;Sprite&gt;</c> resolves them cleanly at runtime.
    /// </summary>
    public sealed class LoadingScreenSpritePostprocessor : AssetPostprocessor
    {
        private const string TargetFolder = "Assets/_PFE/Art/Resources/UI/LoadingScreen/";

        private void OnPreprocessTexture()
        {
            if (string.IsNullOrEmpty(assetPath)) return;

            string normalized = assetPath.Replace('\\', '/');
            if (!normalized.StartsWith(TargetFolder, System.StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var importer = (TextureImporter)assetImporter;
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.mipmapEnabled = false;
            importer.alphaIsTransparency = true;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.maxTextureSize = 2048;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.filterMode = UnityEngine.FilterMode.Bilinear;
        }
    }
}
