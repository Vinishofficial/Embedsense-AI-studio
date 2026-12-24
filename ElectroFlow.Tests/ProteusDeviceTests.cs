using ElectroFlow.App.ViewModels;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Import;
using ElectroFlow.Core.Models;

namespace ElectroFlow.Tests;

public class ProteusDeviceTests
{
    [Fact]
    public void IndexUsesLiveDeviceArtworkAndDistinctGroundPins()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string index = Path.Combine(folder.FullName, "Board.IDX");
            string library = Path.ChangeExtension(index, ".LIB");
            File.WriteAllBytes(index, []);
            Assert.Throws<FileNotFoundException>(() => ProteusLibraryImporter.ImportFromFile(index));

            // One v400 directory entry, a lead, a signed rectangle, a curve, two numbered pins.
            using (var writer = new BinaryWriter(File.Create(library)))
            {
                writer.Write("DEVICE LIBRARY\x1a\0"u8);
                writer.Write(400);
                writer.Write(1);
                writer.Write(1);
                writer.Write(0);
                writer.Write("Demo Board\0"u8);
                writer.Seek(96, SeekOrigin.Begin);
                writer.Write(112);
                writer.Seek(112, SeekOrigin.Begin);
                writer.Write(308);
                writer.Write(304);
                writer.Write(2);
                writer.Write(1);
                writer.Write(212);
                writer.Write(3);
                writer.Write(1);
                writer.Write(60);
                writer.Write(52);
                writer.Write((short)512);
                writer.Write(34);
                writer.Write(new byte[20]);
                writer.Write("COMPONENT\0"u8);
                writer.Write(0);
                writer.Write(0);
                writer.Write(228600);
                writer.Write(-228600);
                void Shape(byte kind, params int[] coordinates)
                {
                    int length = 44 + coordinates.Length * 4;
                    writer.Write(length);
                    writer.Write(length - 8);
                    writer.Write(kind);
                    writer.Write((byte)2);
                    writer.Write(34);
                    writer.Write(new byte[20]);
                    writer.Write("COMPONENT\0"u8);
                    foreach (int value in coordinates) writer.Write(value * 12700);
                }
                Shape(1, 10, -10, 0, 80, -40);
                Shape(3, 10, 10, 10, 20, 20, 30, 40, 30);
                for (int i = 0; i < 2; i++)
                {
                    writer.Write(2560);
                    writer.Write(i * 228600);
                    writer.Write(-i * 228600);
                    writer.Write(0);
                    writer.Write("$PINDEFAULT\0GND{00}\0"u8);
                    writer.Write((byte)('1' + i));
                    writer.Write((byte)0);
                }
                writer.Write(0);
            }

            var part = Assert.Single(ProteusLibraryImporter.ImportFromFile(index));
            Assert.Equal("Demo Board", part.DisplayName);
            Assert.Contains("<line", part.CustomSvgMarkup);
            Assert.Contains("x2='20' y2='20'", part.CustomSvgMarkup);
            Assert.Contains("<rect x='10' y='10' width='80' height='40'", part.CustomSvgMarkup);
            Assert.Contains("<path d='M10 -10 C10 -20 20 -30 40 -30'", part.CustomSvgMarkup);
            var pins = part.Geometry!.Pins;
            Assert.Equal(2, pins.Count);
            Assert.All(pins, p => Assert.Equal(PinKind.Ground, p.Kind));
            Assert.NotEqual(pins[0].Name, pins[1].Name);
            Assert.Equal(20, pins[1].LocalX - pins[0].LocalX);
            Assert.Equal(20, pins[1].LocalY - pins[0].LocalY);
            var editor = new ComponentLibraryViewModel { FilterText = "unmatched" };
            editor.ImportLibraryOrModelFile(index);
            var template = editor.BuildTemplate();
            Assert.Equal(part.CustomSvgMarkup, template.CustomSvgMarkup);
            string export = Path.Combine(folder.FullName, "board.efcomp");
            UserComponentLibraryStore.ExportEfcomp(template, export);
            editor.ImportLibraryOrModelFile(export);
            var imported = editor.BuildTemplate();
            Assert.Equal(template.CustomSvgMarkup, imported.CustomSvgMarkup);
            Assert.Equal(pins.Select(p => (p.LocalX, p.LocalY)), imported.Pins.Select(p => (p.LocalX, p.LocalY)));

            // Unsupported graphics must survive as an explicit warning even after export.
            var bytes = File.ReadAllBytes(library);
            bytes[112 + 16 + 12 + 8] = 99;
            File.WriteAllBytes(library, bytes);
            editor.ImportLibraryOrModelFile(index);
            Assert.Contains("unsupported Proteus records 99", editor.PreviewDimensionsText);
            var partial = editor.BuildTemplate();
            Assert.Contains("<rect", partial.CustomSvgMarkup);
            Assert.Contains("Incomplete artwork", partial.DefaultProperties[ComponentPropertyKeys.ArtworkNotice]);
            UserComponentLibraryStore.ExportEfcomp(partial, export);
            editor.ImportLibraryOrModelFile(export);
            Assert.Contains("Incomplete artwork", editor.PreviewDimensionsText);

            File.WriteAllBytes(library, "DEVICE LIBRARY"u8.ToArray());
            Assert.Throws<InvalidDataException>(() => ProteusLibraryImporter.ImportFromFile(index));
        }
        finally
        {
            folder.Delete(true);
        }
    }
}
