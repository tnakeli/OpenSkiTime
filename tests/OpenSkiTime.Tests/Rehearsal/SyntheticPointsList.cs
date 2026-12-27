using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace OpenSkiTime.Tests.Rehearsal;

internal sealed record ListedRacer(string Code, string Surname, string FirstName, int BirthYear, string Gender, string Nation, string Club,
    IReadOnlyDictionary<string, decimal> Points);
internal sealed record ListedDiscipline(string Code, string Gender, int FValue, int MaximumPoints);

/// <summary>
/// An invented FIS points list, described by its contents and packed in the layout of the real download. Codes use the
/// synthetic 99xxxx range and nothing is copied from a FIS list.
/// </summary>
internal sealed record SyntheticPointsList(int Number, int Season, DateOnly Published, DateOnly ValidFrom, DateOnly ValidTo,
    string Category, decimal MinimumPenalty, IReadOnlyList<ListedDiscipline> Disciplines, IReadOnlyList<ListedRacer> Racers)
{
    public string Code => string.Create(CultureInfo.InvariantCulture, $"{Number:00}{Season % 100:00}");

    public byte[] ToArchive()
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var listId = 900 + Number;
            var competitors = new StringBuilder("Competitorid\tSectorcode\tFiscode\tLastname\tFirstname\tGender\tBirthdate\tNationcode\tNationalcode\tSkiclub\tAssociation\tStatus\n");
            var points = new StringBuilder("Recid\tListid\tCompetitorid\tDisciplinecode\tFispoints\tPosition\tPenalty\tLastupdate\n");
            var record = 0;
            for (var i = 0; i < Racers.Count; i++)
            {
                var x = Racers[i];
                competitors.Append(CultureInfo.InvariantCulture,
                    $"{i + 1}\tAL\t{x.Code}\t{x.Surname}\t{x.FirstName}\t{x.Gender}\t{x.BirthYear}-03-01\t{x.Nation}\t\t{x.Club}\t\tA\n");
                foreach (var (discipline, value) in x.Points.OrderBy(p => p.Key, StringComparer.Ordinal))
                { points.Append(CultureInfo.InvariantCulture, $"{++record}\t{listId}\t{i + 1}\t{discipline}\t{value:0.00}\t{i + 1}\t\t{Published:yyyy-MM-dd}\n"); }
            }
            var disciplines = new StringBuilder("Recid\tListid\tSeasoncode\tDisciplinecode\tGender\tZvalue\tFvalue\tMaxpoints\tAdder0\tAdder1\tAdder2\tAdder3\tAdder4\n");
            for (var i = 0; i < Disciplines.Count; i++)
            {
                var x = Disciplines[i];
                disciplines.Append(CultureInfo.InvariantCulture, $"{i + 1}\t{listId}\t{Season}\t{x.Code}\t{x.Gender}\t0.00\t{x.FValue}\t{x.MaximumPoints}\t0\t0\t0\t0\t0\n");
            }
            var prefix = "AL" + Code;
            Add(zip, prefix + "hdr.csv", "Listid\tSeasoncode\tListnumber\tListname\tCalculationdate\tStartracedate\tEndracedate\tValidfrom\tValidto\tLastupdate\n"
                + string.Create(CultureInfo.InvariantCulture, $"{listId}\t{Season}\t{Number}\tSynthetic FIS points list {Number}\t{Published:yyyy-MM-dd}\t{Season - 1}-07-01\t{Published:yyyy-MM-dd}\t{ValidFrom:yyyy-MM-dd}\t{ValidTo:yyyy-MM-dd}\t{Published:yyyy-MM-dd} 04:00:00\n"));
            Add(zip, prefix + "com.csv", competitors.ToString());
            Add(zip, prefix + "pts.csv", points.ToString());
            Add(zip, prefix + "cat.csv", "Recid\tListid\tSeasoncode\tCatcode\tMinfispoints\tMaxfispoints\tLastupdate\n"
                + string.Create(CultureInfo.InvariantCulture, $"1\t{listId}\t{Season}\t{Category}\t{MinimumPenalty:0.00}\t999.99\t{Published:yyyy-MM-dd}\n"));
            Add(zip, prefix + "dis.csv", disciplines.ToString());
            Add(zip, "Fiscategory.txt", "Recid\tSectorcode\tCatcode\tDescription\tDisplayorder\tInuse\tPublished\tRacelevel\tCalautoload\tLastupdate\n"
                + $"1\tAL\t{Category}\tFIS race\t1\t1\t1\t3\t1\t2026-12-01\n");
        }
        return output.ToArray();
    }

    private static void Add(ZipArchive zip, string name, string contents)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(contents);
    }
}
