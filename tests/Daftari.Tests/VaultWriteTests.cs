using Xunit;

namespace Daftari.Tests;

/// <summary>
/// مسارات الكتابة التي تستعملها أداة الطرفية. مبدؤها أن يبقى الخطأ مرئياً وقابلاً
/// للردّ: الإلحاق لا يمسّ ما قبله، والاستبدال يعيد ما أزاله قبل أن يزيله، وكلاهما
/// يفشل بصوتٍ عالٍ بدل أن يُتلف بصمت. والملاحظة المقفلة محجوبة عنهما بالبنية.
/// </summary>
public class VaultWriteTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteNoteAtomically_فشل_منتصف_الكتابة_يحفظ_الأصل(bool encrypted)
    {
        using var t = new TempVault();
        const string password = "كلمة-قوية-7";
        var path = encrypted ? Locked(t, "سرية", "النص الأصلي", password) : t.Note("عادية", "النص الأصلي");
        var original = File.ReadAllBytes(path);
        var replacement = encrypted ? NoteCrypto.Encrypt("نص جديد", NoteCrypto.CreateKey(password)) : System.Text.Encoding.UTF8.GetBytes("نص جديد");

        Assert.Throws<IOException>(() => Vault.WriteNoteAtomically(path, replacement, (stream, bytes) =>
        {
            stream.Write(bytes, 0, bytes.Length / 2);
            throw new IOException("فشل تجريبي");
        }));

        Assert.Equal(original, File.ReadAllBytes(path));
        if (encrypted)
            Assert.Equal("النص الأصلي", NoteCrypto.Decrypt(original, NoteCrypto.DeriveKeyFor(original, password)));
        Assert.Empty(Directory.GetFiles(t.Root, "*.daftari-tmp"));
    }

    [Fact]
    public void WriteNoteAtomically_يستبدل_بلا_علامة_ترميز_أو_مؤقت()
    {
        using var t = new TempVault();
        var path = t.Note("عادية", "قديم");
        var bytes = new System.Text.UTF8Encoding(false).GetBytes("نص جديد");

        Vault.WriteNoteAtomically(path, bytes);

        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(t.Root, "*.daftari-tmp"));
    }

    [Fact]
    public void WriteNoteAtomically_فشل_الاستبدال_ينظف_المؤقت()
    {
        using var t = new TempVault();
        var path = t.Note("عادية", "الأصل");
        var original = File.ReadAllBytes(path);
        using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.ThrowsAny<IOException>(() => Vault.WriteNoteAtomically(path, new byte[] { 1, 2 }));

        locked.Dispose();
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(t.Root, "*.daftari-tmp"));
    }

    [Fact]
    public void WriteNoteAtomically_يرفض_الوجهة_للقراءة_فقط()
    {
        using var t = new TempVault();
        var path = t.Note("عادية", "الأصل");
        var original = File.ReadAllBytes(path);
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        try
        {
            Assert.ThrowsAny<Exception>(() => Vault.WriteNoteAtomically(path, new byte[] { 1, 2 }));
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(t.Root, "*.daftari-tmp"));
        }
        finally { File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly); }
    }

    [Fact]
    public void WriteNoteAtomically_لا_يستبدل_وجهة_ظهرت_أثناء_الكتابة()
    {
        using var t = new TempVault();
        var path = t.Path_("جديدة.md");
        var appeared = System.Text.Encoding.UTF8.GetBytes("ظهر من الخارج");

        Assert.Throws<IOException>(() => Vault.WriteNoteAtomically(path, new byte[] { 1, 2 },
            (stream, bytes) => { stream.Write(bytes); File.WriteAllBytes(path, appeared); }, destinationWasPresent: false));

        Assert.Equal(appeared, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(t.Root, "*.daftari-tmp"));
    }

    [Fact]
    public void WriteNoteAtomically_ينشئ_الوجهة_المحذوفة()
    {
        using var t = new TempVault();
        var path = t.Path_("محذوفة.md");
        var bytes = System.Text.Encoding.UTF8.GetBytes("أعيد إنشاؤها");
        Vault.WriteNoteAtomically(path, bytes);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(t.Root, "*.daftari-tmp"));
    }

    [Fact]
    public void SetTaskDone_يحفظ_الملاحظة_العادية_دون_ملف_مؤقت()
    {
        using var t = new TempVault();
        var path = t.Note("عادية.md", "- [ ] مهمة\n");

        Assert.True(t.Vault.SetTaskDone(path, 0, true));

        Assert.Equal("- [x] مهمة\r\n", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(t.Root, "*.daftari-tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void الملف_المؤقت_اليتيم_لا_يظهر_في_التعداد_أو_البحث()
    {
        using var t = new TempVault();
        var ordinary = t.Note("عادية.md", "علامةفريدة");
        var encrypted = Locked(t, "سرية", "نص مقفل");
        var orphan = t.Path_("~1234abcd.daftari-tmp");
        File.WriteAllText(orphan, "علامةفريدة");

        Assert.Contains(ordinary, t.Vault.AllNotes());
        Assert.Contains(encrypted, t.Vault.EncryptedNotes());
        Assert.DoesNotContain(orphan, t.Vault.AllNotes());
        Assert.DoesNotContain(orphan, t.Vault.EncryptedNotes());
        var hits = t.Vault.Search("علامةفريدة").ToList();
        Assert.Contains(hits, hit => hit.FilePath == ordinary);
        Assert.DoesNotContain(hits, hit => hit.FilePath == orphan);
    }

    static string Locked(TempVault t, string name, string content, string password = "كلمة-قوية-7")
    {
        var path = t.Path_(name + NoteCrypto.Extension);
        File.WriteAllBytes(path, NoteCrypto.Encrypt(content, NoteCrypto.CreateKey(password)));
        return path;
    }

    // ---------- الإلحاق ----------

    [Fact]
    public void AppendToNote_يضيف_في_الآخر_ويحفظ_ما_قبله()
    {
        using var t = new TempVault();
        var path = t.Note("ملاحظة.md", "# عنوان\r\nالسطر الأصلي\r\n");

        Assert.True(t.Vault.AppendToNote(path, "سطرٌ مُلحق"));

        var after = File.ReadAllText(path);
        Assert.Contains("السطر الأصلي", after);
        Assert.Contains("سطرٌ مُلحق", after);
        Assert.True(after.IndexOf("السطر الأصلي") < after.IndexOf("سطرٌ مُلحق"));
    }

    [Fact]
    public void AppendToNote_يفصل_بسطر_جديد_إن_لم_ينته_الأصل_به()
    {
        using var t = new TempVault();
        var path = t.Note("ملاحظة.md", "بلا سطر أخير");

        t.Vault.AppendToNote(path, "المُلحق");

        Assert.Equal(2, File.ReadAllLines(path).Length);
    }

    [Fact]
    public void AppendToNote_يرفض_ملاحظة_مقفلة_ولا_يكتب_فوقها()
    {
        using var t = new TempVault();
        var path = Locked(t, "سرّية", "نصّ سرّي");
        var before = File.ReadAllBytes(path);

        Assert.False(t.Vault.AppendToNote(path, "اقتحام"));

        Assert.Equal(before, File.ReadAllBytes(path));
    }

    // ---------- استبدال نطاق أسطر ----------

    [Fact]
    public void ReplaceLines_يعيد_النص_المُزال_ويضع_الجديد_مكانه()
    {
        using var t = new TempVault();
        var path = t.Note("ملاحظة.md", "الأول\r\nالثاني\r\nالثالث\r\n");

        Assert.True(t.Vault.ReplaceLines(path, 2, 2, "البديل", out var removed));

        Assert.Equal("الثاني", removed);
        Assert.Equal(new[] { "الأول", "البديل", "الثالث" }, File.ReadAllLines(path));
    }

    [Fact]
    public void ReplaceLines_يستبدل_نطاقاً_كاملاً_بسطر_واحد()
    {
        using var t = new TempVault();
        var path = t.Note("ملاحظة.md", "أ\r\nب\r\nج\r\nد\r\n");

        Assert.True(t.Vault.ReplaceLines(path, 2, 3, "بديل واحد", out var removed));

        Assert.Equal("ب\nج", removed);
        Assert.Equal(new[] { "أ", "بديل واحد", "د" }, File.ReadAllLines(path));
    }

    [Theory]
    [InlineData("")]        // فارغ حقيقي
    [InlineData("\n")]      // ما تمرّره الصدفة حين يُراد «لا شيء»
    [InlineData("\r\n")]
    public void ReplaceLines_ببديل_خالٍ_يشطب_ولا_يترك_سطراً_فارغاً(string replacement)
    {
        using var t = new TempVault();
        var path = t.Note("ملاحظة.md", "أ\r\nفقرة تُشطب\r\nوبقيتها\r\nد\r\n");

        Assert.True(t.Vault.ReplaceLines(path, 2, 3, replacement, out var removed));

        Assert.Equal("فقرة تُشطب\nوبقيتها", removed);
        Assert.Equal(new[] { "أ", "د" }, File.ReadAllLines(path));
    }

    [Theory]
    [InlineData(0, 1)]      // قبل الأول
    [InlineData(1, 9)]      // بعد الأخير
    [InlineData(3, 2)]      // نطاق مقلوب
    public void ReplaceLines_يرفض_مدى_خاطئاً_ولا_يمس_الملف(int from, int to)
    {
        using var t = new TempVault();
        var path = t.Note("ملاحظة.md", "أ\r\nب\r\nج\r\n");
        var before = File.ReadAllText(path);

        Assert.False(t.Vault.ReplaceLines(path, from, to, "بديل", out var removed));

        Assert.Equal("", removed);
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void ReplaceLines_أرقام_أسطره_هي_أرقام_البحث_نفسها()
    {
        using var t = new TempVault();
        var path = t.Note("ملاحظة.md", "أ\r\nالمطلوبة\r\nج\r\n");
        var hit = t.Vault.Search("المطلوبة").Single();

        // البحث يعدّ من صفر ويعرضه من واحد؛ فالسطر المعروض هو LineNumber + 1
        Assert.True(t.Vault.ReplaceLines(path, hit.LineNumber + 1, hit.LineNumber + 1, "بديل", out var removed));

        Assert.Equal("المطلوبة", removed);
    }

    [Fact]
    public void ReplaceLines_يرفض_ملاحظة_مقفلة_ولا_يكتب_فوقها()
    {
        using var t = new TempVault();
        var path = Locked(t, "سرّية", "سطر\nآخر");
        var before = File.ReadAllBytes(path);

        Assert.False(t.Vault.ReplaceLines(path, 1, 1, "اقتحام", out _));

        Assert.Equal(before, File.ReadAllBytes(path));
    }

    // ---------- أثر الكتابة ----------

    [Fact]
    public void RecordWrite_يترك_أثراً_يقرؤه_السجلّ()
    {
        using var t = new TempVault();
        var path = t.Note("مجلد/ملاحظة.md", "محتوى");

        t.Vault.RecordWrite("append", path, "+2 أسطر");

        var e = Assert.Single(t.Vault.Renames());
        Assert.Equal("append", e.Kind);
        Assert.Equal(Path.Combine("مجلد", "ملاحظة"), e.From);
        Assert.Equal("+2 أسطر", e.To);
    }

    [Fact]
    public void تعذّر_السجلّ_لا_يمنع_الكتابة()
    {
        using var t = new TempVault();
        var path = t.Note("ملاحظة.md", "الأصل\r\n");
        File.WriteAllText(Path.Combine(t.Root, Vault.MetaFolderName), "عائق");   // ملف مكان المجلد

        Assert.True(t.Vault.AppendToNote(path, "المُلحق"));
        t.Vault.RecordWrite("append", path, "+1 سطر");

        Assert.Contains("المُلحق", File.ReadAllText(path));
        Assert.Empty(t.Vault.Renames());
    }
}
