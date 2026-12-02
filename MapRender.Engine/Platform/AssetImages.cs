using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;
using MapRender.Raster;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>Package images (ms-appx:///...) as pixels, for the map's marker sprites. Reading and decoding happen off the UI thread;
    /// the awaiting caller resumes on the UI thread.</summary>
    public static class AssetImages
    {
        /// <summary>Loads a PNG from the package and defines it as a sprite of the overlay model.
        /// <paramref name="anchorX"/>/<paramref name="anchorY"/>: the pixel of the image that sits on the marker's position, from its top-left corner.</summary>
        public static async Task DefineSpriteAsync(OverlayModel model, string id, string msAppxUri, float anchorX, float anchorY)
        {
            SpriteImage image = await LoadAsync(msAppxUri);
            if (image == null) return;
            model.DefineTexture(new OverlayTexture { Id = id, Width = image.Width, Height = image.Height, Argb = image.Pixels, AnchorX = anchorX, AnchorY = anchorY });
        }

        public static async Task<SpriteImage> LoadAsync(string msAppxUri)
        {
            try
            {
                StorageFile file = await StorageFile.GetFileFromApplicationUriAsync(new Uri(msAppxUri));
                IBuffer buffer = await FileIO.ReadBufferAsync(file);
                byte[] bytes = buffer.ToArray();
                return await Task.Run(() => new RTImageDecoder().Decode(bytes));
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("AssetImages: " + msAppxUri + " failed: " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }
        }
    }
}
