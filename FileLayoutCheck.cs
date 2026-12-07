namespace DivaScanner.WinForms;

/// <summary>What a row directly under a heading of the 文件覆盖与缺失 page stands for.</summary>
internal enum FileRowKind { Mod, File }

/// <summary>
/// 按Mod and 按文件 make one promise about every heading on the file page: the rows directly under
/// it are mods, or they are files. Each section used to lay its own rows out, and two of them --
/// 无内容损失 and ⚠ 重复游戏本体数据的数据库 -- were handed 按Mod and listed files anyway, with
/// nothing to notice. A section now says what each row it puts under a heading stands for, and
/// this names every heading where that is not what the arrangement asked for -- including a row
/// put there without saying anything, which is how a new section would get it wrong.
///
/// Prerequisite: the rows are registered at the moment they are put under a heading. A row added
/// some other way is reported as unregistered, which is the point; a row registered with the wrong
/// kind is only caught if the kind given is the truth about the row.
/// </summary>
internal static class FileLayoutCheck
{
    /// <param name="headings">
    /// Each heading's text and the rows directly under it: the row's text, and what it was
    /// registered as, or null when it was not registered.
    /// </param>
    /// <returns>One line per heading that breaks the promise, naming the first row that does.</returns>
    public static List<string> Violations(
        IEnumerable<(string Heading, IEnumerable<(string Row, FileRowKind? Kind)> Rows)> headings,
        FileRowKind expected)
    {
        var found = new List<string>();
        foreach (var (heading, rows) in headings)
        {
            foreach (var (row, kind) in rows)
            {
                if (kind == expected) continue;
                found.Add($"「{heading}」下的「{row}」");
                break;
            }
        }
        return found;
    }
}
