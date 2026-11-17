using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>3D models from the package, as the renderer's <see cref="MapMesh"/>. The package carries them in the app's own .mdl format
    /// (made from the FBX by tools/fbx2mdl.py - the phone has no FBX reader): MDL3 (see tools/fbx2mdl.py for the layout).</summary>
    public static class AssetModels
    {
        /// <summary>Loads the textures, then the mesh, and defines both on the overlay model. The mesh is defined last, so a mesh the renderer
        /// can see always has its textures. A failure is logged and leaves the model undefined (nothing is drawn).</summary>
        public static async Task DefineAsync(OverlayModel model, string meshId, string mdlUri, string[] textureUris)
        {
            try
            {
                var textureIds = new string[textureUris.Length];
                for (int i = 0; i < textureUris.Length; i++)
                {
                    var texture = await AssetImages.LoadAsync(textureUris[i]);
                    if (texture == null) return;
                    textureIds[i] = meshId + "-texture-" + i;
                    model.DefineTexture(new OverlayTexture { Id = textureIds[i], Width = texture.Width, Height = texture.Height, Argb = texture.Pixels });
                }

                StorageFile file = await StorageFile.GetFileFromApplicationUriAsync(new Uri(mdlUri));
                IBuffer buffer = await FileIO.ReadBufferAsync(file);
                byte[] bytes = buffer.ToArray();
                MapMesh mesh = await Task.Run(() => Parse(meshId, textureIds, bytes));
                if (mesh != null) model.DefineMesh(mesh);
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("AssetModels: " + mdlUri + " failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static MapMesh Parse(string id, string[] textureIds, byte[] bytes)
        {
            using (var reader = new BinaryReader(new MemoryStream(bytes)))
            {
                if (reader.ReadByte() != 'M' || reader.ReadByte() != 'D' || reader.ReadByte() != 'L' || reader.ReadByte() != '3')
                {
                    Terrain3DLog.Write("AssetModels: " + id + " is not a .mdl (MDL3) file");
                    return null;
                }
                int vertexCount = reader.ReadInt32();
                int indexCount = reader.ReadInt32();
                float length = reader.ReadSingle();
                int boneCount = reader.ReadInt32();
                int frameCount = reader.ReadInt32();
                float fps = reader.ReadSingle();

                var mesh = new MapMesh { Id = id, Textures = textureIds, LengthMeters = length, BoneCount = boneCount, FrameCount = frameCount, FramesPerSecond = fps };
                int submeshCount = reader.ReadInt32();
                mesh.Submeshes = new int[submeshCount * 3];
                for (int i = 0; i < mesh.Submeshes.Length; i++) mesh.Submeshes[i] = reader.ReadInt32();
                mesh.Vertices = ReadFloats(reader, vertexCount * MapMesh.FloatsPerVertex);
                if (boneCount > 0)
                {
                    mesh.BoneIndices = reader.ReadBytes(vertexCount * 4);
                    mesh.BoneWeights = reader.ReadBytes(vertexCount * 4);
                }
                mesh.Indices = new ushort[indexCount];
                for (int i = 0; i < indexCount; i++) mesh.Indices[i] = reader.ReadUInt16();
                if (boneCount > 0) mesh.FrameMatrices = ReadFloats(reader, frameCount * boneCount * 12);
                return mesh;
            }
        }

        private static float[] ReadFloats(BinaryReader reader, int count)
        {
            var result = new float[count];
            for (int i = 0; i < count; i++) result[i] = reader.ReadSingle();
            return result;
        }
    }
}
