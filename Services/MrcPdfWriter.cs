using System.Globalization;
using System.Text;

namespace PdfCompressor.Services;

/// <summary>
/// Writes a spec-compliant PDF containing either 1-bit monochrome pages or 2-layer MRC pages
/// (low-res JPEG background + high-res 1-bit ImageMask foreground).
/// </summary>
public static class MrcPdfWriter
{
    public static void WritePdf(string outputPath, IReadOnlyList<ProcessedPageResult> pages)
    {
        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        var offsets = new List<long> { 0 }; // index 0 is free object 0

        void WriteAscii(string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            fs.Write(bytes, 0, bytes.Length);
        }

        int BeginObject()
        {
            offsets.Add(fs.Position);
            int objNum = offsets.Count - 1;
            WriteAscii($"{objNum} 0 obj\n");
            return objNum;
        }

        void EndObject() => WriteAscii("endobj\n");

        int WriteStreamObject(string dictEntries, byte[] data)
        {
            int objNum = BeginObject();
            WriteAscii($"<< {dictEntries} /Length {data.Length} >>\nstream\n");
            fs.Write(data, 0, data.Length);
            WriteAscii("\nendstream\n");
            EndObject();
            return objNum;
        }

        // Header with binary comment
        fs.Write(Encoding.ASCII.GetBytes("%PDF-1.5\n%\xE2\xE3\xCF\xD3\n"));

        // Reserve object 1 (Catalog) and object 2 (Pages) -> write them after pages or reserve IDs
        // Easiest: assign IDs sequentially by writing Page/Image/Content objects starting at ID 3,
        // wait: xref must be in object-number order! So let's pre-allocate IDs:
        // 1 = Catalog, 2 = Pages, then for each page i:
        //   if mono: imgId, contentId, pageId (3 objects)
        //   if MRC:  bgId, maskId, contentId, pageId (4 objects)
        // Writing in exact ID order 1, 2, 3... makes xref trivial and 100% compliant.

        var pageObjIds = new List<int>(pages.Count);
        int nextId = 3;
        foreach (var p in pages)
        {
            int count = p.IsMonochrome ? 3 : 4;
            pageObjIds.Add(nextId + count - 1);
            nextId += count;
        }

        // Object 1: Catalog
        BeginObject();
        WriteAscii("<< /Type /Catalog /Pages 2 0 R >>\n");
        EndObject();

        // Object 2: Pages
        BeginObject();
        string kids = string.Join(" ", pageObjIds.Select(id => $"{id} 0 R"));
        WriteAscii($"<< /Type /Pages /Count {pages.Count} /Kids [{kids}] >>\n");
        EndObject();

        // Page objects
        for (int i = 0; i < pages.Count; i++)
        {
            var p = pages[i];
            string wPt = p.WidthPt.ToString("0.###", CultureInfo.InvariantCulture);
            string hPt = p.HeightPt.ToString("0.###", CultureInfo.InvariantCulture);

            if (p.IsMonochrome)
            {
                int imgId = WriteStreamObject(
                    $"/Type /XObject /Subtype /Image /Width {p.WidthPx} /Height {p.HeightPx} " +
                    "/ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /FlateDecode",
                    p.Mask1BitFlate);

                byte[] contentBytes = Encoding.ASCII.GetBytes($"q {wPt} 0 0 {hPt} 0 0 cm /Im1 Do Q\n");
                int contentId = WriteStreamObject("", contentBytes);

                BeginObject();
                WriteAscii(
                    $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {wPt} {hPt}] " +
                    $"/Resources << /XObject << /Im1 {imgId} 0 R >> >> /Contents {contentId} 0 R >>\n");
                EndObject();
            }
            else
            {
                int bgId = WriteStreamObject(
                    $"/Type /XObject /Subtype /Image /Width {p.BgWidthPx} /Height {p.BgHeightPx} " +
                    "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
                    p.BgJpegBytes!);

                int maskId = WriteStreamObject(
                    $"/Type /XObject /Subtype /Image /Width {p.WidthPx} /Height {p.HeightPx} " +
                    "/ImageMask true /BitsPerComponent 1 /Decode [1 0] /Filter /FlateDecode",
                    p.Mask1BitFlate);

                byte[] contentBytes = Encoding.ASCII.GetBytes(
                    $"q {wPt} 0 0 {hPt} 0 0 cm /BG Do Q\n0 0 0 rg\nq {wPt} 0 0 {hPt} 0 0 cm /MK Do Q\n");
                int contentId = WriteStreamObject("", contentBytes);

                BeginObject();
                WriteAscii(
                    $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {wPt} {hPt}] " +
                    $"/Resources << /XObject << /BG {bgId} 0 R /MK {maskId} 0 R >> >> /Contents {contentId} 0 R >>\n");
                EndObject();
            }
        }

        // Cross-reference table
        long xrefPos = fs.Position;
        WriteAscii($"xref\n0 {offsets.Count}\n");
        WriteAscii("0000000000 65535 f \n");
        for (int i = 1; i < offsets.Count; i++)
        {
            WriteAscii($"{offsets[i]:D10} 00000 n \n");
        }

        WriteAscii($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
    }
}
