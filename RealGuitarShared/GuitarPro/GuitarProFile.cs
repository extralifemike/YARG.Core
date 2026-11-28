using System.IO;

namespace YARG.Core.Chart.RealGuitar.GuitarPro
{
    /// <summary>Opens any Guitar Pro file (.gp3, .gp4, .gp5, .gpx, .gp), whatever its extension says.</summary>
    public static class GuitarProFile
    {
        public static readonly string[] Extensions = { ".gp", ".gpx", ".gp5", ".gp4", ".gp3" };

        public static bool HasGuitarProExtension(string path)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            foreach (var e in Extensions)
            {
                if (e == extension)
                    return true;
            }
            return false;
        }

        public static GpSong Load(string path) => Load(File.ReadAllBytes(path));

        public static GpSong Load(byte[] data)
        {
            if (GpifReader.IsZip(data))
                return GpifReader.ReadZip(data);
            if (GpifReader.IsGpx(data))
                return GpifReader.ReadGpx(data);
            if (GpBinaryReader.LooksLikeGuitarPro(data))
                return GpBinaryReader.Read(data);
            throw new InvalidDataException("This isn't a Guitar Pro file (or it's a version that isn't supported).");
        }
    }
}
