using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms.Automation;
using Markdig;

namespace Daftari;

public class MainForm : AppForm
{
    readonly Settings settings = Settings.Load();
    Vault vault = null!;

    readonly SplitContainer split = new();
    readonly TreeView tree = new();
    readonly TextBox editor = new();
    readonly MenuStrip menu = new();
    readonly StatusStrip statusStrip = new();
    readonly ToolStripStatusLabel statusLabel = new();
    readonly ToolStripStatusLabel countLabel = new("");
    readonly System.Windows.Forms.Timer autosaveTimer = new() { Interval = 30_000 };
    readonly System.Windows.Forms.Timer countTimer = new() { Interval = 400 };

    string? currentNote;
    bool dirty;
    bool loading;
    string lastFind = "";

    // بصمة وقت الملاحظة المفتوحة كما قرأناها من القرص: تكشف أي تعديل خارجي
    // (Obsidian، مزامنة سحابية، محرر آخر) قبل أن نكتب فوقه
    DateTime currentNoteStamp;
    bool resolvingConflict;

    /// <summary>
    /// تصير true بعد ظهور النافذة. قبلها تُتجاهل أحداث اختيار الشجرة، لأن TreeView
    /// يختار أول عقدة تلقائياً عند إنشاء مقبضه فيفتح ملاحظة غير التي طلبها المستخدم.
    /// </summary>
    bool formReady;

    // سجل التراجع والإعادة: حقل النص القياسي يدعم خطوة واحدة فقط، فنحتفظ بسجل كامل بأنفسنا.
    // التعديلات المتتابعة خلال فترة قصيرة تُجمع في خطوة واحدة كي لا يتراجع المستخدم حرفاً حرفاً.
    readonly List<(string Text, int Caret)> undoStack = new();
    readonly List<(string Text, int Caret)> redoStack = new();
    readonly System.Windows.Forms.Timer burstTimer = new() { Interval = 700 };
    string lastText = "";
    bool applyingHistory;
    bool editBurst;

    /// <summary>
    /// وضع القراءة (F9): يقفل يدَ المستخدم في المحرّر ويبقي التحديد والنسخ والتنقّل.
    /// لا يُحفظ عند الإغلاق — كل تشغيلٍ يبدأ في التحرير، فلا يُفتح التطبيق يوماً
    /// على حقلٍ لا يقبل الكتابة ولا يُعرف السبب.
    /// </summary>
    bool readOnlyMode;
    /// <summary>
    /// ما يجب أن يبقى عليه النصّ في وضع القراءة. يتجدّد مع كل تحميلٍ من القرص —
    /// ومنه ما تكتبه أداة الطرفية — فالوضع يقفل يدَ المستخدم لا الكتابةَ المشروعة.
    /// </summary>
    string readOnlySnapshot = "";
    DateTime lastReadOnlyNotice = DateTime.MinValue;
    ToolStripMenuItem? readOnlyItem;

    public MainForm()
    {
        L.En = settings.Language == "en";

        Text = L.T("دفتري", "Daftari");
        RightToLeft = L.Rtl;
        RightToLeftLayout = L.RtlLayout;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1000, 680);
        MinimumSize = new Size(640, 440);
        Font = new Font("Segoe UI", 11f);
        KeyPreview = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        statusLabel.Text = L.T("جاهز", "Ready");

        BuildMenu();
        BuildLayout();
        OpenVault(settings.ResolveVaultPath());

        // الحفظ الدوري، أو التقاط أي تعديل خارجي حين لا توجد تعديلات محلية
        autosaveTimer.Tick += (_, _) => { if (dirty) SaveCurrent(); else RefreshIfChangedExternally(); };
        autosaveTimer.Start();
        // العودة إلى التطبيق بعد التحرير في برنامج آخر: أنسب لحظة لالتقاط التغيير
        Activated += (_, _) => RefreshIfChangedExternally();

        // بعد ظهور النافذة: نثبّت الملاحظة المقصودة في الشجرة ونعيد موضع المؤشر،
        // لأن كليهما قد يضيع أثناء إنشاء مقابض العناصر.
        Shown += (_, _) =>
        {
            formReady = true;
            if (currentNote == null || !File.Exists(currentNote)) return;
            SelectNodeFor(currentNote);
            if (settings.CaretPositions.TryGetValue(currentNote, out int saved))
            {
                editor.Select(Math.Clamp(saved, 0, editor.TextLength), 0);
                editor.ScrollToCaret();
            }
        };
        countTimer.Tick += (_, _) => { countTimer.Stop(); UpdateCount(); };
        burstTimer.Tick += (_, _) => { burstTimer.Stop(); editBurst = false; };

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.F6)
            {
                // من الشجرة إلى المحرر، ومن أي مكان آخر إلى الشجرة —
                // حتى لو ضاع التركيز في عنصر غير متوقع يبقى F6 مخرجاً مضموناً
                if (tree.Focused) editor.Focus(); else FocusTree();
                e.SuppressKeyPress = true;
            }
            // Ctrl+Tab لا يصلح اختصار قائمة في WinForms، فنلتقطه على مستوى النافذة
            else if (e.Control && !e.Shift && !e.Alt && e.KeyCode == Keys.Tab)
            {
                ToggleLastNote();
                e.SuppressKeyPress = true;
            }
            // بديل لقائمة المهام لمن تصله توليفات Ctrl+Shift (بعض الأجهزة تعترضها)
            else if (e.Control && e.Shift && !e.Alt && e.KeyCode == Keys.O)
            {
                ShowTasks();
                e.SuppressKeyPress = true;
            }
        };

        FormClosing += (_, _) =>
        {
            RememberCaret();
            SaveCurrent();
            SyncTitleToFileName(false);
            settings.Save();
            BackupOnExit();
            // محو مفاتيح الجلسة من الذاكرة عند الخروج
            foreach (var k in sessionKeys.Values) k.Wipe();
            sessionKeys.Clear();
        };
    }

    // ---------- بناء الواجهة ----------

    void BuildLayout()
    {
        tree.Dock = DockStyle.Fill;
        tree.HideSelection = false;
        tree.RightToLeftLayout = L.RtlLayout;
        tree.AccessibleName = L.T("شجرة الملاحظات", "Notes tree");
        tree.BorderStyle = BorderStyle.None;
        tree.BackColor = Color.FromArgb(245, 246, 248);
        tree.ItemHeight = 30;
        tree.ShowLines = false;
        tree.FullRowSelect = true;
        tree.AfterSelect += Tree_AfterSelect;
        tree.KeyDown += Tree_KeyDown;
        tree.ContextMenuStrip = BuildTreeContextMenu();
        // النقر بالزر الأيمن يحدّد العقدة تحته أولاً كي تعمل قائمة السياق عليها
        tree.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
            {
                var n = tree.GetNodeAt(e.X, e.Y);
                if (n != null) tree.SelectedNode = n;
            }
        };

        editor.Multiline = true;
        editor.WordWrap = settings.WordWrap;
        editor.ScrollBars = settings.WordWrap ? ScrollBars.Vertical : ScrollBars.Both;
        editor.AcceptsReturn = true;
        editor.AcceptsTab = true;
        editor.MaxLength = int.MaxValue;
        editor.HideSelection = false;
        editor.Dock = DockStyle.Fill;
        editor.BorderStyle = BorderStyle.None;
        editor.Font = new Font("Segoe UI", settings.FontSize);
        editor.AccessibleName = L.T("محرر الملاحظة", "Note editor");
        editor.RightToLeft = settings.EditorRightToLeft ? RightToLeft.Yes : RightToLeft.No;
        editor.TextChanged += (_, _) =>
        {
            if (loading)
            {
                // التحميل من القرص مشروعٌ في وضع القراءة أيضاً — ومنه ما تكتبه أداة الطرفية —
                // فتتجدّد اللقطة بدل أن تردّه شبكةُ الأمان تحت
                if (readOnlyMode) readOnlySnapshot = editor.Text;
                return;
            }
            // شبكة الأمان: أيّ تغييرٍ في وضع القراءة لم يأتِ من تحميل يُردّ فوراً،
            // فأمرٌ يُضاف مستقبلاً ويُنسى حارسُه عند مدخله لا يستطيع أن يكتب
            if (readOnlyMode) { RestoreReadOnlySnapshot(); return; }
            dirty = true;
            countTimer.Stop();
            countTimer.Start();
            if (applyingHistory) return;
            if (!editBurst)
            {
                undoStack.Add((lastText, editor.SelectionStart));
                // كل لقطة نسخة كاملة من النص، فنحد العمق حمايةً للذاكرة مع الملاحظات الكبيرة
                if (undoStack.Count > 100) undoStack.RemoveAt(0);
                redoStack.Clear();
                editBurst = true;
            }
            burstTimer.Stop();
            burstTimer.Start();
            lastText = editor.Text;
        };
        // مغادرة المحرر لحظة مناسبة لمزامنة اسم الملف مع العنوان (لا أثناء الكتابة)
        editor.Leave += (_, _) => SyncTitleToFileName(false);
        // كتابة القوس المربع الثاني تفتح منتقي الملاحظات لإكمال الرابط.
        // نلتقطها في KeyPress (لا TextChanged) كي لا تنطلق عند اللصق أو التحميل،
        // ونؤجل بالطابور حتى يُدرج القوس فعلاً في النص.
        editor.KeyPress += (_, e) =>
        {
            if (readOnlyMode)
            {
                // الحقل يتجاهل الضغطة بصمت، والصمت مربِكٌ لمن لا يرى — فيُنبَّه.
                // والنسخ Ctrl+C محرفُ تحكّم فلا يدخل هنا. ولا منتقي إكمال: كان سيُدرج نصّاً
                if (!char.IsControl(e.KeyChar) || e.KeyChar is '\b' or '\r') NoticeReadOnly();
                return;
            }
            if (!settings.LinkAutocomplete) return;
            int caret = editor.SelectionStart;
            if (caret < 1 || caret > editor.TextLength) return;
            var before = editor.Text[caret - 1];

            if (e.KeyChar == '[' && before == '[') BeginInvoke(CompleteWikiLink);
            // وسم لا عنوان: الشرطة في أول السطر عنوان Markdown، أما بعد مسافة فهي وسم
            else if (e.KeyChar == '#' && (before == ' ' || before == '\t' || before == '(')) BeginInvoke(CompleteTag);
        };
        editor.KeyDown += (_, e) =>
        {
            // Delete واللصق والقصّ لا تمرّ بـKeyPress بمحرفٍ مطبوع، فتُلتقط هنا
            if (readOnlyMode && !e.Shift &&
                (e.KeyCode == Keys.Delete || (e.Control && (e.KeyCode == Keys.V || e.KeyCode == Keys.X))))
                NoticeReadOnly();

            if (e.Control && e.KeyCode == Keys.A)
            {
                editor.SelectAll();
                e.SuppressKeyPress = true;
            }
            // Ctrl+سهم حسب وضع الالتفاف: في وضع التفاف الأسطر (القراءة) يتنقل بين الفقرات،
            // وفي وضع تعطيل الالتفاف (الهيكل) يتنقل بين عناوين الملاحظة فقط.
            // (حقل النص القياسي يمرّر العرض فقط عند Ctrl+سهم دون تحريك المؤشر، فننفذه بأنفسنا ليتبعه NVDA)
            else if (e.Control && !e.Alt && !e.Shift &&
                     (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down))
            {
                bool down = e.KeyCode == Keys.Down;
                if (settings.WordWrap) MoveByParagraph(down);
                else JumpHeading(down);
                e.SuppressKeyPress = true;
            }
            else if (e.Control && e.Shift && !e.Alt &&
                     (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down))
            {
                SelectByParagraph(down: e.KeyCode == Keys.Down);
                e.SuppressKeyPress = true;
            }
            // القفز بين العناوين: البديل المتاح لطي الأقسام داخل المحرر
            else if (e.Alt && !e.Control && !e.Shift &&
                     (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down))
            {
                JumpHeading(down: e.KeyCode == Keys.Down);
                e.SuppressKeyPress = true;
            }
            else if (e.Control && e.Shift && e.KeyCode == Keys.Z)
            {
                Redo();
                e.SuppressKeyPress = true;
            }
            // بديل لتبديل المهمة لمن تصله توليفات Ctrl+Shift
            else if (e.Control && e.Shift && !e.Alt && e.KeyCode == Keys.X)
            {
                ToggleTaskAtCaret();
                e.SuppressKeyPress = true;
            }
        };

        var editorHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 12, 16, 12),
            BackColor = Color.White
        };
        editorHost.Controls.Add(editor);

        split.Dock = DockStyle.Fill;
        split.SplitterWidth = 6;
        split.BackColor = Color.FromArgb(226, 228, 232);
        split.Panel1.BackColor = tree.BackColor;
        split.Panel1.Padding = new Padding(6);
        split.Panel1.Controls.Add(tree);
        split.Panel2.Controls.Add(editorHost);
        // ضبط أبعاد الفاصل يؤجَّل إلى Load: تعيين SplitterDistance/MinSize يتطلب
        // أن يكون للفاصل عرضه النهائي، وإلا رمى استثناء يُسقط التطبيق عند الإقلاع.
        Load += (_, _) => ApplySavedLayout();
        // حفظ موضع الفاصل عند تحريكه (يبقى محفوظاً بين الجلسات)
        split.SplitterMoved += (_, _) => { if (!split.Panel1Collapsed) settings.SplitterDistance = split.SplitterDistance; };

        statusStrip.SizingGrip = false;
        statusStrip.Items.Add(statusLabel);
        statusStrip.Items.Add(new ToolStripStatusLabel { Spring = true });
        statusStrip.Items.Add(countLabel);

        Controls.Add(split);
        Controls.Add(statusStrip);
        Controls.Add(menu);
        MainMenuStrip = menu;
    }

    static ToolStripMenuItem MI(string text, Keys keys, EventHandler onClick, string? shortcutText = null)
    {
        var mi = new ToolStripMenuItem(text, null, onClick);
        if (keys != Keys.None) mi.ShortcutKeys = keys;
        if (shortcutText != null) mi.ShortcutKeyDisplayString = shortcutText;
        return mi;
    }

    void BuildMenu()
    {
        var file = new ToolStripMenuItem(L.T("&ملف", "&File"));
        file.DropDownItems.Add(MI(L.T("ملاحظة جديدة...", "New note..."), Keys.Control | Keys.N, (_, _) => NewNote()));
        // مفتاح وظيفي: توليفات Ctrl+Shift قد تعترضها خدمات تبديل لغة الإدخال فلا تصل للتطبيق
        file.DropDownItems.Add(MI(L.T("ملاحظة من قالب...", "New note from template..."), Keys.F7, (_, _) => NewNoteFromTemplate()));
        file.DropDownItems.Add(MI(L.T("مجلد جديد...", "New folder..."), Keys.Control | Keys.Shift | Keys.N, (_, _) => NewFolder()));
        file.DropDownItems.Add(MI(L.T("إعادة تسمية...", "Rename..."), Keys.F2, (_, _) => RenameSelected()));
        file.DropDownItems.Add(MI(L.T("نقل إلى...", "Move to..."), Keys.Control | Keys.Shift | Keys.M, (_, _) => MoveSelected()));
        file.DropDownItems.Add(MI(L.T("إظهار في مستكشف الملفات", "Show in File Explorer"), Keys.None, (_, _) => RevealSelected()));
        file.DropDownItems.Add(MI(L.T("حذف (نقل إلى المحذوفات)", "Delete (move to trash)"), Keys.None, (_, _) => DeleteSelected(), "Delete"));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(MI(L.T("قفل الملاحظة بكلمة مرور...", "Lock note with a password..."), Keys.None, (_, _) => LockSelectedNote()));
        file.DropDownItems.Add(MI(L.T("تغيير كلمة مرور الملاحظة...", "Change the note's password..."), Keys.None, (_, _) => ChangeNotePassword()));
        file.DropDownItems.Add(MI(L.T("إزالة القفل عن الملاحظة...", "Remove the note's lock..."), Keys.None, (_, _) => UnlockSelectedNote()));
        // Ctrl+Shift+L محجوز عالمياً لبرنامج آخر على بعض الأجهزة، فاستُبدل بمفتاح وظيفي
        file.DropDownItems.Add(MI(L.T("إقفال كل الملاحظات المفتوحة", "Lock all unlocked notes"), Keys.F8, (_, _) => LockAllSessions()));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(MI(L.T("حفظ", "Save"), Keys.Control | Keys.S, (_, _) => { SaveCurrent(announce: true); SyncTitleToFileName(true); }));
        file.DropDownItems.Add(MI(L.T("تحديث الشجرة", "Refresh tree"), Keys.F5, (_, _) => { LoadTree(); Announce(L.T("تم تحديث شجرة الملاحظات", "Notes tree refreshed")); }));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(MI(L.T("تصدير الملاحظة إلى HTML...", "Export note to HTML..."), Keys.None, (_, _) => ExportNoteHtml()));
        file.DropDownItems.Add(MI(L.T("تصدير القبو كله إلى HTML...", "Export the whole vault to HTML..."), Keys.None, (_, _) => ExportVaultHtml()));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(MI(L.T("نسخة احتياطية الآن", "Back up now"), Keys.Control | Keys.Shift | Keys.B, (_, _) => BackupNow()));
        file.DropDownItems.Add(MI(L.T("استعادة نسخة احتياطية...", "Restore a backup..."), Keys.None, (_, _) => RestoreBackup()));
        file.DropDownItems.Add(MI(L.T("الإعدادات...", "Settings..."), Keys.Control | Keys.Oemcomma, (_, _) => OpenSettings(), "Ctrl+,"));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(MI(L.T("فتح قبو آخر...", "Open another vault..."), Keys.Control | Keys.O, (_, _) => ChooseVault()));
        file.DropDownItems.Add(MI(L.T("فتح مجلد القبو في مستكشف الملفات", "Open vault folder in File Explorer"), Keys.None, (_, _) => Process.Start("explorer.exe", vault.Root)));
        file.DropDownItems.Add(MI(L.T("المحذوفات...", "Trash..."), Keys.None, (_, _) => OpenTrash()));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(MI(L.T("خروج", "Exit"), Keys.None, (_, _) => Close(), "Alt+F4"));

        var edit = new ToolStripMenuItem(L.T("&تحرير", "&Edit"));
        edit.DropDownItems.Add(MI(L.T("تراجع", "Undo"), Keys.Control | Keys.Z, (_, _) => Undo()));
        edit.DropDownItems.Add(MI(L.T("إعادة", "Redo"), Keys.Control | Keys.Y, (_, _) => Redo()));
        edit.DropDownItems.Add(new ToolStripSeparator());
        edit.DropDownItems.Add(MI(L.T("بحث في الملاحظة...", "Find in note..."), Keys.Control | Keys.F, (_, _) => FindInNote()));
        edit.DropDownItems.Add(MI(L.T("العثور على التالي", "Find next"), Keys.F3, (_, _) => FindNext()));
        edit.DropDownItems.Add(MI(L.T("بحث واستبدال...", "Find and replace..."), Keys.Control | Keys.H, (_, _) => ReplaceInNote()));
        edit.DropDownItems.Add(new ToolStripSeparator());
        edit.DropDownItems.Add(MI(L.T("إدراج رابط لملاحظة...", "Insert link to a note..."), Keys.Control | Keys.K, (_, _) => InsertLink()));
        edit.DropDownItems.Add(MI(L.T("إدراج كتلة كود...", "Insert code block..."), Keys.Control | Keys.Shift | Keys.K, (_, _) => InsertCodeBlock()));
        edit.DropDownItems.Add(MI(L.T("جدول: إنشاء أو تحرير...", "Table: create or edit..."), Keys.Control | Keys.Shift | Keys.G, (_, _) => EditTable()));
        edit.DropDownItems.Add(MI(L.T("مهمة: إنشاء أو تبديل الإنجاز", "Task: create or toggle done"), Keys.F4, (_, _) => ToggleTaskAtCaret()));
        edit.DropDownItems.Add(MI(L.T("إدراج التاريخ والوقت", "Insert date and time"), Keys.Control | Keys.Shift | Keys.T, (_, _) => InsertTimestamp()));
        edit.DropDownItems.Add(MI(L.T("نسخ الملاحظة كاملة", "Copy entire note"), Keys.Control | Keys.Shift | Keys.C, (_, _) => CopyNote()));
        edit.DropDownItems.Add(MI(L.T("نسخ مسار الملف", "Copy file path"), Keys.Control | Keys.Shift | Keys.U, (_, _) => CopySelectedPath()));
        edit.DropDownItems.Add(MI(L.T("معاينة HTML في المتصفح", "HTML preview in browser"), Keys.Control | Keys.Shift | Keys.H, (_, _) => PreviewHtml()));

        var view = new ToolStripMenuItem(L.T("&عرض", "&View"));
        view.DropDownItems.Add(BuildSortMenu());
        view.DropDownItems.Add(new ToolStripSeparator());
        view.DropDownItems.Add(MI(L.T("تبديل اتجاه النص", "Toggle text direction"), Keys.Control | Keys.Shift | Keys.D, (_, _) => ToggleDirection()));
        view.DropDownItems.Add(MI(L.T("تبديل التفاف الأسطر", "Toggle word wrap"), Keys.Control | Keys.Shift | Keys.W, (_, _) => ToggleWrap()));
        // مفتاحٌ بلا مُعدِّل عمداً: توليفات Ctrl+Shift+حرف لا يصلها بعض المستخدمين
        readOnlyItem = MI(L.T("وضع القراءة: منع التحرير", "Reading mode: no editing"), Keys.F9, (_, _) => ToggleReadOnly());
        view.DropDownItems.Add(readOnlyItem);
        view.DropDownItems.Add(MI(L.T("تكبير الخط", "Increase font size"), Keys.Control | Keys.Oemplus, (_, _) => ChangeFont(+1), "Ctrl+="));
        view.DropDownItems.Add(MI(L.T("تصغير الخط", "Decrease font size"), Keys.Control | Keys.OemMinus, (_, _) => ChangeFont(-1), "Ctrl+-"));
        view.DropDownItems.Add(new ToolStripSeparator());
        view.DropDownItems.Add(MI(L.T("إظهار أو إخفاء شجرة الملاحظات", "Show or hide the notes tree"), Keys.Control | Keys.Shift | Keys.S, (_, _) => ToggleTree()));

        var nav = new ToolStripMenuItem(L.T("&انتقال", "&Navigate"));
        nav.DropDownItems.Add(MI(L.T("فتح ملاحظة بسرعة...", "Quick open note..."), Keys.Control | Keys.P, (_, _) => QuickOpen()));
        nav.DropDownItems.Add(MI(L.T("الملاحظة السابقة", "Previous note"), Keys.None, (_, _) => ToggleLastNote(), "Ctrl+Tab"));
        nav.DropDownItems.Add(MI(L.T("الملاحظات الأخيرة...", "Recent notes..."), Keys.Control | Keys.R, (_, _) => ShowRecent()));
        nav.DropDownItems.Add(MI(L.T("المعدّلة حديثاً...", "Recently modified..."), Keys.Control | Keys.Shift | Keys.R, (_, _) => ShowRecentlyModified()));
        nav.DropDownItems.Add(MI(L.T("الملاحظات المثبّتة...", "Pinned notes..."), Keys.Control | Keys.Shift | Keys.P, (_, _) => ShowPinned()));
        nav.DropDownItems.Add(MI(L.T("تثبيت الملاحظة أو إلغاء تثبيتها", "Pin or unpin the note"), Keys.None, (_, _) => TogglePinned()));
        nav.DropDownItems.Add(MI(L.T("أين أنا؟", "Where am I?"), Keys.Control | Keys.I, (_, _) => AnnounceWhereAmI()));
        nav.DropDownItems.Add(MI(L.T("اتباع الرابط عند المؤشر", "Follow link at caret"), Keys.Control | Keys.Enter, (_, _) => FollowLink()));
        nav.DropDownItems.Add(MI(L.T("الروابط الواردة...", "Backlinks..."), Keys.Control | Keys.B, (_, _) => ShowBacklinks()));
        nav.DropDownItems.Add(MI(L.T("الروابط الصادرة...", "Outgoing links..."), Keys.Control | Keys.L, (_, _) => ShowOutgoingLinks()));
        nav.DropDownItems.Add(MI(L.T("عناوين الملاحظة...", "Note headings..."), Keys.Control | Keys.J, (_, _) => ShowHeadings()));
        nav.DropDownItems.Add(MI(L.T("الوسوم...", "Tags..."), Keys.Control | Keys.T, (_, _) => ShowTags()));
        nav.DropDownItems.Add(MI(L.T("كل المهام...", "All tasks..."), Keys.Control | Keys.M, (_, _) => ShowTasks()));
        nav.DropDownItems.Add(MI(L.T("ملاحظة اليوم", "Today's note"), Keys.Control | Keys.D, (_, _) => OpenDailyNote()));
        nav.DropDownItems.Add(new ToolStripSeparator());
        nav.DropDownItems.Add(MI(L.T("البحث في كل الملاحظات...", "Search all notes..."), Keys.Control | Keys.Shift | Keys.F, (_, _) => SearchVault()));
        nav.DropDownItems.Add(new ToolStripSeparator());
        nav.DropDownItems.Add(MI(L.T("الانتقال إلى المحرر", "Go to editor"), Keys.Control | Keys.E, (_, _) => editor.Focus()));
        nav.DropDownItems.Add(MI(L.T("الانتقال إلى شجرة الملاحظات", "Go to notes tree"), Keys.Control | Keys.Shift | Keys.E, (_, _) => FocusTree()));

        var help = new ToolStripMenuItem(L.T("&مساعدة", "&Help"));
        help.DropDownItems.Add(MI(L.T("الاختصارات", "Shortcuts"), Keys.F1, (_, _) => new HelpForm(HelpText).ShowDialog(this)));
        help.DropDownItems.Add(MI(L.T("حول دفتري", "About Daftari"), Keys.None, (_, _) =>
            Msg(L.T("دفتري — تطبيق ملاحظات عربي متوافق مع قارئ الشاشة NVDA.\nالملاحظات ملفات Markdown عادية داخل مجلد القبو، متوافقة مع Obsidian.",
                    "Daftari — an Arabic-first note-taking app built for the NVDA screen reader.\nNotes are plain Markdown files inside the vault folder, compatible with Obsidian."))));

        menu.Items.AddRange(new ToolStripItem[] { file, edit, view, nav, help });
    }

    /// <summary>قائمة الترتيب: ثلاث مجموعات خيارات محدّدة (radio) يعلنها NVDA، تُطبَّق فوراً وتُحفظ.</summary>
    ToolStripMenuItem BuildSortMenu()
    {
        var sort = new ToolStripMenuItem(L.T("ترتيب الملاحظات", "Sort notes"));

        ToolStripMenuItem Radio(string text, Func<bool> isOn, Action apply)
        {
            var mi = new ToolStripMenuItem(text) { Tag = isOn };
            mi.Click += (_, _) =>
            {
                apply();
                settings.Save();
                LoadTree();
                Announce(text);
            };
            return mi;
        }

        sort.DropDownItems.Add(Radio(L.T("حسب الاسم", "By name"), () => settings.SortKey == "name", () => settings.SortKey = "name"));
        sort.DropDownItems.Add(Radio(L.T("حسب تاريخ التعديل", "By modified date"), () => settings.SortKey == "modified", () => settings.SortKey = "modified"));
        sort.DropDownItems.Add(Radio(L.T("حسب تاريخ الإنشاء", "By created date"), () => settings.SortKey == "created", () => settings.SortKey = "created"));
        sort.DropDownItems.Add(new ToolStripSeparator());
        sort.DropDownItems.Add(Radio(L.T("تصاعدي", "Ascending"), () => !settings.SortDescending, () => settings.SortDescending = false));
        sort.DropDownItems.Add(Radio(L.T("تنازلي", "Descending"), () => settings.SortDescending, () => settings.SortDescending = true));
        sort.DropDownItems.Add(new ToolStripSeparator());
        sort.DropDownItems.Add(Radio(L.T("المجلدات أولاً", "Folders first"), () => settings.Grouping == "folders", () => settings.Grouping = "folders"));
        sort.DropDownItems.Add(Radio(L.T("الملاحظات أولاً", "Notes first"), () => settings.Grouping == "notes", () => settings.Grouping = "notes"));
        sort.DropDownItems.Add(Radio(L.T("مختلط", "Mixed"), () => settings.Grouping == "mixed", () => settings.Grouping = "mixed"));

        // تحديث علامات الاختيار من الإعدادات الحالية عند كل فتح للقائمة
        sort.DropDownOpening += (_, _) =>
        {
            foreach (var item in sort.DropDownItems.OfType<ToolStripMenuItem>())
                if (item.Tag is Func<bool> on) item.Checked = on();
        };
        return sort;
    }

    /// <summary>قائمة سياق الشجرة (مفتاح Applications أو Shift+F10) تتكيّف مع نوع العنصر المحدد.</summary>
    ContextMenuStrip BuildTreeContextMenu()
    {
        var cm = new ContextMenuStrip { RightToLeft = L.Rtl };
        ToolStripMenuItem Item(string text, Action onClick) => new(text, null, (_, _) => onClick());

        cm.Opening += (_, e) =>
        {
            cm.Items.Clear();
            if (tree.SelectedNode?.Tag is not string path) { e.Cancel = true; return; }
            bool isRoot = string.Equals(path, vault.Root, StringComparison.OrdinalIgnoreCase);
            bool isFolder = Directory.Exists(path);
            bool isNote = File.Exists(path);

            if (isNote)
            {
                bool locked = NoteCrypto.IsEncrypted(path);
                if (!locked) cm.Items.Add(Item(L.T("فتح كـ HTML في المتصفح", "Open as HTML in browser"), PreviewHtml));
                cm.Items.Add(Item(L.T("إعادة تسمية...", "Rename..."), RenameSelected));
                cm.Items.Add(Item(L.T("نقل إلى...", "Move to..."), MoveSelected));
                cm.Items.Add(Item(L.T("إظهار في مستكشف الملفات", "Show in File Explorer"), RevealSelected));
                cm.Items.Add(Item(L.T("نسخ مسار الملف", "Copy file path"), CopySelectedPath));
                cm.Items.Add(Item(L.T("تثبيت أو إلغاء التثبيت", "Pin or unpin"), TogglePinned));
                cm.Items.Add(new ToolStripSeparator());
                if (locked)
                {
                    cm.Items.Add(Item(L.T("تغيير كلمة المرور...", "Change password..."), ChangeNotePassword));
                    cm.Items.Add(Item(L.T("إزالة القفل...", "Remove lock..."), UnlockSelectedNote));
                }
                else cm.Items.Add(Item(L.T("قفل بكلمة مرور...", "Lock with a password..."), LockSelectedNote));
                cm.Items.Add(new ToolStripSeparator());
                cm.Items.Add(Item(L.T("حذف", "Delete"), DeleteSelected));
            }
            else if (isFolder || isRoot)
            {
                cm.Items.Add(Item(L.T("ملاحظة جديدة هنا...", "New note here..."), NewNote));
                cm.Items.Add(Item(L.T("مجلد جديد هنا...", "New folder here..."), NewFolder));
                cm.Items.Add(new ToolStripSeparator());
                cm.Items.Add(Item(L.T("مشاركة كـ zip...", "Share as zip..."), () => ShareFolderZip(path)));
                cm.Items.Add(Item(L.T("إظهار في مستكشف الملفات", "Show in File Explorer"), RevealSelected));
                cm.Items.Add(Item(L.T("نسخ مسار المجلد", "Copy folder path"), CopySelectedPath));
                if (!isRoot)
                {
                    cm.Items.Add(Item(L.T("إعادة تسمية...", "Rename..."), RenameSelected));
                    cm.Items.Add(Item(L.T("نقل إلى...", "Move to..."), MoveSelected));
                    cm.Items.Add(new ToolStripSeparator());
                    cm.Items.Add(Item(L.T("حذف", "Delete"), DeleteSelected));
                }
            }
            else { e.Cancel = true; }
        };
        return cm;
    }

    // ---------- القبو والشجرة ----------

    void OpenVault(string path)
    {
        vault = new Vault(path);
        vault.EncryptedWriter = WriteEncryptedNote;
        settings.VaultPath = path;
        settings.Save();
        if (!vault.AllNotes().Any())
            vault.CreateNote(vault.Root, L.T("أهلاً بك", "Welcome"), WelcomeText);
        currentNote = null;
        loading = true;
        editor.Text = "";
        loading = false;
        dirty = false;
        ResetHistory();
        LoadTree();
        // فتح آخر ملاحظة فتحها المستخدم إن كانت ما تزال موجودة، وإلا أول ملاحظة
        var target = settings.RecentNotes.FirstOrDefault(p =>
                         File.Exists(p) && p.StartsWith(vault.Root, StringComparison.OrdinalIgnoreCase))
                     ?? vault.AllNotes().OrderBy(p => p).FirstOrDefault();
        if (target != null) OpenNote(target);
    }

    void ChooseVault()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = L.T("اختر مجلد القبو (سيُنشأ إن لم يكن موجوداً)", "Choose the vault folder (created if missing)"),
            UseDescriptionForTitle = true,
            SelectedPath = vault.Root
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            SaveCurrent();
            OpenVault(dlg.SelectedPath);
            Announce(L.T($"تم فتح القبو {Path.GetFileName(vault.Root)}", $"Opened vault {Path.GetFileName(vault.Root)}"));
        }
    }

    void LoadTree()
    {
        var selected = currentNote;
        tree.BeginUpdate();
        tree.Nodes.Clear();
        var rootNode = new TreeNode(Path.GetFileName(vault.Root)) { Tag = vault.Root };
        AddChildren(rootNode, vault.Root);
        tree.Nodes.Add(rootNode);
        rootNode.Expand();
        tree.EndUpdate();
        if (selected != null) SelectNodeFor(selected);
    }

    void AddChildren(TreeNode parent, string dir)
    {
        List<string> dirs, files;
        try
        {
            dirs = Directory.GetDirectories(dir)
                .Where(d => { var n = Path.GetFileName(d);
                              return !n.StartsWith('.') && !string.Equals(n, Vault.TrashFolderName, StringComparison.OrdinalIgnoreCase); })
                .ToList();
            // الملاحظات العادية والمقفلة معاً في الشجرة (المقفلة خارج الفهرس والبحث فقط)
            files = Directory.GetFiles(dir, "*.md")
                .Concat(Directory.GetFiles(dir, "*" + NoteCrypto.Extension))
                .ToList();
        }
        catch { return; }

        Sort(dirs);
        Sort(files);

        // ترتيب العرض: المجلدات أولاً، أو الملاحظات أولاً، أو مختلط (الكل معاً بنفس المعيار)
        IEnumerable<(string Path, bool IsDir)> ordered = settings.Grouping switch
        {
            "notes" => files.Select(f => (f, false)).Concat(dirs.Select(d => (d, true))),
            "mixed" => SortMixed(dirs, files),
            _ => dirs.Select(d => (d, true)).Concat(files.Select(f => (f, false))),
        };

        foreach (var (path, isDir) in ordered)
        {
            if (isDir)
            {
                var n = new TreeNode(Path.GetFileName(path)) { Tag = path };
                AddChildren(n, path);
                parent.Nodes.Add(n);
            }
            else
            {
                // نُلحق "مقفلة" بالاسم كي يعلنها NVDA بوضوح عند التنقل في الشجرة
                var label = NoteCrypto.IsEncrypted(path)
                    ? L.T($"{vault.DisplayName(path)} (مقفلة)", $"{vault.DisplayName(path)} (locked)")
                    : vault.DisplayName(path);
                parent.Nodes.Add(new TreeNode(label) { Tag = path });
            }
        }
    }

    static DateTime FileTime(string path, bool created)
    {
        try
        {
            return created ? File.GetCreationTimeUtc(path) : File.GetLastWriteTimeUtc(path);
        }
        catch { return DateTime.MinValue; }
    }

    /// <summary>مقارنة عنصرين حسب معيار الترتيب المختار (الاسم أو التاريخ).</summary>
    int CompareItems(string a, string b) => settings.SortKey switch
    {
        "modified" => FileTime(a, false).CompareTo(FileTime(b, false)),
        "created" => FileTime(a, true).CompareTo(FileTime(b, true)),
        _ => string.Compare(Path.GetFileNameWithoutExtension(a),
                Path.GetFileNameWithoutExtension(b), StringComparison.CurrentCultureIgnoreCase),
    };

    void Sort(List<string> paths)
    {
        paths.Sort(CompareItems);
        if (settings.SortDescending) paths.Reverse();
    }

    IEnumerable<(string Path, bool IsDir)> SortMixed(List<string> dirs, List<string> files)
    {
        var all = dirs.Select(d => (Path: d, IsDir: true))
            .Concat(files.Select(f => (Path: f, IsDir: false)))
            .ToList();
        all.Sort((x, y) => CompareItems(x.Path, y.Path));
        if (settings.SortDescending) all.Reverse();
        return all;
    }

    TreeNode? FindNode(TreeNodeCollection nodes, string path)
    {
        foreach (TreeNode n in nodes)
        {
            if (string.Equals(n.Tag as string, path, StringComparison.OrdinalIgnoreCase)) return n;
            var found = FindNode(n.Nodes, path);
            if (found != null) return found;
        }
        return null;
    }

    void SelectNodeFor(string path)
    {
        var node = FindNode(tree.Nodes, path);
        if (node != null && tree.SelectedNode != node)
            tree.SelectedNode = node;
    }

    void Tree_AfterSelect(object? sender, TreeViewEventArgs e)
    {
        // نفتح فقط حين يختار المستخدم بنفسه (بلوحة المفاتيح أو الفأرة).
        // الاختيار البرمجي أو التلقائي عند إنشاء الشجرة يأتي بـ Unknown، وكان يخطف
        // الملاحظة المفتوحة عند بدء التشغيل فيُفتح أول عنصر بدل آخر ملاحظة.
        if (e.Action != TreeViewAction.ByKeyboard && e.Action != TreeViewAction.ByMouse) return;
        if (!formReady) return;
        // الفتح من الشجرة صامت: NVDA يعلن عقدة الشجرة بنفسه،
        // وإعلاننا "فُتحت الملاحظة" كان يقاطعه فتبدو الأسهم معطلة.
        // والمقفلة لا تُفتح بمجرد المرور عليها كي لا تعترض نافذة كلمة المرور التنقل.
        if (e.Node?.Tag is string path && File.Exists(path) &&
            !string.Equals(path, currentNote, StringComparison.OrdinalIgnoreCase))
            OpenNote(path, announceOpen: false, promptForPassword: false);
    }

    void Tree_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.SuppressKeyPress = true; }
        else if (e.KeyCode == Keys.Enter)
        {
            if (tree.SelectedNode?.Tag is string p && File.Exists(p))
            {
                // Enter طلب صريح للفتح: هنا فقط تُطلب كلمة مرور الملاحظة المقفلة
                if (!string.Equals(p, currentNote, StringComparison.OrdinalIgnoreCase))
                    OpenNote(p);
                if (string.Equals(p, currentNote, StringComparison.OrdinalIgnoreCase))
                    editor.Focus();
            }
            e.SuppressKeyPress = true;
        }
    }

    /// <summary>
    /// يجبر انتقال تركيز حقيقياً إلى المحرر بعد إغلاق الحوارات النمطية.
    /// استدعاء Focus مباشرة بعد إغلاق حوار قد لا يُنتج حدث تركيز جديداً،
    /// فيفقد NVDA التتبع: لا يردد الأحرف المكتوبة ولا يتابع حركة الأسهم.
    /// نؤجل بالطابور ثم نفلت التركيز ونمسكه من جديد ليصدر حدث لا يفوته NVDA.
    /// </summary>
    void FocusEditorFresh(string announcement = "")
    {
        BeginInvoke(() =>
        {
            ActiveControl = null;
            editor.Focus();
            if (announcement.Length > 0) Announce(announcement, interrupt: false);
        });
    }

    // ---------- فتح وحفظ ----------

    /// <summary>
    /// مفاتيح الجلسة للملاحظات المقفلة: تبقى في الذاكرة حتى إقفال الكل أو إغلاق التطبيق،
    /// فلا يُطلب من المستخدم كتابة كلمة المرور مع كل حفظ.
    /// </summary>
    readonly Dictionary<string, NoteKey> sessionKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// يعيد كتابة ملاحظة مقفلة مشفّرةً بمفتاح جلستها — الطريق الوحيد الذي يسمح للقبو
    /// بتعديل ملاحظة مقفلة (إنجاز مهمة، تحويل إشارة إلى رابط، تحديث روابط بعد إعادة تسمية).
    /// يعيد false إن لم يكن مفتاحها مفتوحاً، فلا يُكتب شيء ولا تتلف الملاحظة.
    /// </summary>
    /// <remarks>
    /// لا يحدّث <c>currentNoteStamp</c> عمداً حتى لو كانت الملاحظة مفتوحة في المحرر:
    /// نريد أن يمر التعديل بكشف التغيّر الخارجي نفسه الذي يمر به تعديل الملاحظات العادية
    /// (ShowTasks ← RefreshIfChangedExternally ← ReloadFromDisk)، فيُعاد تحميل المحرر
    /// مفكوك التشفير بدل أن يبقى نصه قديماً فيُكتب فوق التعديل عند الحفظ التالي.
    /// </remarks>
    bool WriteEncryptedNote(string path, string text)
    {
        if (!sessionKeys.TryGetValue(path, out var key)) return false;
        try { Vault.WriteNoteAtomically(path, NoteCrypto.Encrypt(text, key)); return true; }
        catch { return false; }
    }

    /// <summary>
    /// يقرأ نص ملاحظة، ويطلب كلمة المرور إن كانت مقفلة ولم يُفتح مفتاحها في هذه الجلسة.
    /// يعيد false إن ألغى المستخدم أو فشل فك التشفير، فلا تتغيّر حالة المحرر.
    /// </summary>
    /// <param name="allowPrompt">
    /// false عند المرور بالملاحظة في الشجرة بالأسهم: لا تُفتح نافذة كلمة المرور
    /// كي يبقى التنقل حراً، وتُفتح المقفلة بضغط Enter صراحةً.
    /// </param>
    bool TryReadNote(string path, out string text, bool allowPrompt = true)
    {
        text = "";
        if (!NoteCrypto.IsEncrypted(path))
        {
            try { text = File.ReadAllText(path); return true; }
            catch (Exception ex) { Msg(L.T("تعذر فتح الملاحظة: ", "Could not open the note: ") + ex.Message); return false; }
        }

        byte[] data;
        try { data = File.ReadAllBytes(path); }
        catch (Exception ex) { Msg(L.T("تعذر فتح الملاحظة: ", "Could not open the note: ") + ex.Message); return false; }

        if (sessionKeys.TryGetValue(path, out var known))
        {
            try
            {
                text = NoteCrypto.Decrypt(data, known);
                vault.SetUnlockedContent(path, text);
                return true;
            }
            catch { sessionKeys.Remove(path); }   // مفتاح لم يعد صالحاً (تغيّر الملف مثلاً)
        }

        if (!allowPrompt) return false;   // مرور عابر في الشجرة: لا نقاطع المستخدم بطلب كلمة مرور

        var password = InputBox.Show(this,
            L.T($"ملاحظة مقفلة: {vault.DisplayName(path)}", $"Locked note: {vault.DisplayName(path)}"),
            L.T("كلمة المرور:", "Password:"), "", allowEmpty: false, password: true);
        if (password == null) { Announce(L.T("أُلغي فتح الملاحظة المقفلة", "Opening the locked note was cancelled")); return false; }

        try
        {
            var key = NoteCrypto.DeriveKeyFor(data, password);
            text = NoteCrypto.Decrypt(data, key);
            sessionKeys[path] = key;
            vault.SetUnlockedContent(path, text);   // تدخل البحث والمهام ما دامت مفتوحة
            return true;
        }
        catch (CryptographicException)
        {
            Msg(L.T("كلمة المرور غير صحيحة، أو الملف تالف أو عُبث به.",
                    "Wrong password, or the file is damaged or tampered with."));
            return false;
        }
        catch (Exception ex)
        {
            Msg(L.T("تعذّر فك التشفير: ", "Could not decrypt: ") + ex.Message);
            return false;
        }
    }

    /// <summary>يحفظ موضع مؤشر الكتابة في الملاحظة الحالية للعودة إليه لاحقاً.</summary>
    void RememberCaret()
    {
        if (currentNote == null || loading) return;
        settings.CaretPositions[currentNote] = editor.SelectionStart;
        if (settings.CaretPositions.Count > 200)
            foreach (var stale in settings.CaretPositions.Keys.Where(k => !File.Exists(k)).Take(100).ToList())
                settings.CaretPositions.Remove(stale);
    }

    void OpenNote(string path, int line = -1, bool announceOpen = true, bool promptForPassword = true)
    {
        RememberCaret();
        SaveCurrent();
        if (!File.Exists(path)) { Announce(L.T("الملف غير موجود", "File not found")); return; }
        if (!TryReadNote(path, out string text, promptForPassword)) return;

        loading = true;
        editor.Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        loading = false;
        currentNote = path;
        currentNoteStamp = StampOf(path);
        dirty = false;
        ResetHistory();
        Text = $"{vault.DisplayName(path)} — {L.T("دفتري", "Daftari")}";

        // موضع المؤشر: السطر المطلوب، وإلا آخر موضع كنت فيه في هذه الملاحظة
        editor.SelectionStart = line >= 0
            ? LineStartIndex(editor.Text, line)
            : settings.CaretPositions.TryGetValue(path, out int saved) ? Math.Clamp(saved, 0, editor.TextLength) : 0;
        editor.SelectionLength = 0;
        editor.ScrollToCaret();

        settings.RecentNotes.Remove(path);
        settings.RecentNotes.Insert(0, path);
        if (settings.RecentNotes.Count > 15)
            settings.RecentNotes.RemoveRange(15, settings.RecentNotes.Count - 15);

        SelectNodeFor(path);
        UpdateCount();
        if (announceOpen)
            Announce(L.T($"فُتحت الملاحظة {vault.DisplayName(path)}", $"Opened note {vault.DisplayName(path)}"));
    }

    void SaveCurrent(bool announce = false)
    {
        if (currentNote == null || !dirty)
        {
            if (announce) Announce(L.T("لا توجد تغييرات للحفظ", "No changes to save"));
            return;
        }
        if (!ResolveExternalChange()) return;   // عولج التعارض بإعادة تحميل، فلا نكتب
        try
        {
            if (NoteCrypto.IsEncrypted(currentNote))
            {
                if (!sessionKeys.TryGetValue(currentNote, out var key))
                {
                    // لا مفتاح في الجلسة: لا نكتب شيئاً كي لا نتلف الملف المقفل
                    Announce(L.T("الملاحظة مقفلة ولا يمكن حفظها دون فتحها أولاً",
                                 "The note is locked and cannot be saved before unlocking it"));
                    return;
                }
                Vault.WriteNoteAtomically(currentNote, NoteCrypto.Encrypt(editor.Text, key));
                // نسخة الجلسة هي مصدر البحث والمهام لهذه الملاحظة، فتُحدَّث مع كل حفظ
                vault.SetUnlockedContent(currentNote, editor.Text);
            }
            else Vault.WriteNoteAtomically(currentNote, new UTF8Encoding(false).GetBytes(editor.Text));

            dirty = false;
            currentNoteStamp = StampOf(currentNote);
            if (announce) Announce(L.T("تم الحفظ", "Saved"));
        }
        catch (Exception ex) { Msg(L.T("تعذر الحفظ: ", "Could not save: ") + ex.Message); }
    }

    static DateTime StampOf(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    /// <summary>
    /// يتحقق قبل الحفظ من أن الملف لم يتغيّر على القرص منذ قراءتنا له.
    /// يعيد true إذا جاز الحفظ، وfalse إذا عولج التعارض بإعادة التحميل بدل الكتابة.
    /// </summary>
    bool ResolveExternalChange()
    {
        if (currentNote == null || resolvingConflict) return true;
        if (!File.Exists(currentNote)) return true;              // حُذف من الخارج: نعيد كتابته حفاظاً على النص
        if (currentNoteStamp == DateTime.MinValue) return true;   // لا بصمة موثوقة
        var onDisk = StampOf(currentNote);
        if (onDisk == currentNoteStamp) return true;              // لا تغيير خارجي

        resolvingConflict = true;
        autosaveTimer.Stop();
        try
        {
            using var dlg = new ConflictForm(vault.DisplayName(currentNote));
            dlg.ShowDialog(this);
            switch (dlg.Choice)
            {
                case ConflictChoice.KeepMine:
                    currentNoteStamp = onDisk;                    // نتجاوز الفحص ونكتب فوقه
                    return true;

                case ConflictChoice.ReloadDisk:
                    ReloadFromDisk(L.T("أُعيد تحميل نسخة القرص", "Reloaded the version from disk"));
                    return false;

                default: // SaveCopy — الأسلم: لا يضيع نص
                    try
                    {
                        var suffix = L.T($"نسختي {DateTime.Now:yyyy-MM-dd HHmm}", $"my copy {DateTime.Now:yyyy-MM-dd HHmm}");
                        var copy = vault.SaveSideCopy(currentNote, suffix, editor.Text);
                        ReloadFromDisk(L.T($"حُفظت نسختك في {vault.DisplayName(copy)}، وفُتحت نسخة القرص",
                                           $"Your version was saved as {vault.DisplayName(copy)}; the disk version is now open"));
                        LoadTree();
                    }
                    catch (Exception ex)
                    {
                        Msg(L.T("تعذّر حفظ نسختك: ", "Could not save your version: ") + ex.Message);
                        return false;
                    }
                    return false;
            }
        }
        finally
        {
            resolvingConflict = false;
            autosaveTimer.Start();
        }
    }

    /// <summary>يعيد تحميل الملاحظة المفتوحة من القرص مع الحفاظ على موضع المؤشر قدر الإمكان.</summary>
    void ReloadFromDisk(string announcement)
    {
        if (currentNote == null || !File.Exists(currentNote)) return;
        try
        {
            if (!TryReadNote(currentNote, out string fresh)) return;
            int caret = editor.SelectionStart;
            loading = true;
            editor.Text = fresh.Replace("\r\n", "\n").Replace("\n", "\r\n");
            loading = false;
            dirty = false;
            currentNoteStamp = StampOf(currentNote);
            ResetHistory();
            editor.Select(Math.Min(caret, editor.TextLength), 0);
            editor.ScrollToCaret();
            UpdateCount();
            if (announcement.Length > 0) Announce(announcement);
        }
        catch (Exception ex)
        {
            loading = false;
            Msg(L.T("تعذّرت إعادة التحميل: ", "Could not reload: ") + ex.Message);
        }
    }

    /// <summary>
    /// تحديث صامت للملاحظة المفتوحة إن تغيّرت على القرص ولا توجد تعديلات غير محفوظة —
    /// فلا يصل المستخدم أصلاً إلى حالة تعارض في الحالة الشائعة.
    /// </summary>
    void RefreshIfChangedExternally()
    {
        if (currentNote == null || dirty || loading || resolvingConflict) return;
        if (!File.Exists(currentNote) || currentNoteStamp == DateTime.MinValue) return;
        if (StampOf(currentNote) == currentNoteStamp) return;
        ReloadFromDisk(L.T("حُدّثت الملاحظة من القرص بعد تعديل خارجي",
                           "The note was refreshed from disk after an external change"));
    }

    // ---------- إنشاء وإعادة تسمية وحذف ----------

    string TargetFolder()
    {
        if (tree.SelectedNode?.Tag is string p)
        {
            if (Directory.Exists(p)) return p;
            if (File.Exists(p)) return Path.GetDirectoryName(p)!;
        }
        return vault.Root;
    }

    void NewNote()
    {
        var name = InputBox.Show(this, L.T("ملاحظة جديدة", "New note"), L.T("اسم الملاحظة الجديدة:", "Name of the new note:"));
        if (name == null) return;
        var path = vault.CreateNote(TargetFolder(), name, $"# {name}\r\n\r\n");
        // الفتح وتحديث الشجرة أولاً، ثم انتقال تركيز حقيقي مؤجل إلى المحرر
        // يعقبه إعلان غير مقاطع كي يُسمعا معاً بالترتيب
        OpenNote(path, announceOpen: false);
        editor.SelectionStart = editor.TextLength;
        LoadTree();
        FocusEditorFresh(L.T($"أُنشئت الملاحظة {vault.DisplayName(path)}", $"Created note {vault.DisplayName(path)}"));
    }

    /// <summary>
    /// ينشئ ملاحظة من قالب مختار، بعد ملء متغيّراته ووضع المؤشر حيث حدّده القالب.
    /// </summary>
    void NewNoteFromTemplate()
    {
        var templates = vault.Templates().ToList();
        if (templates.Count == 0)
        {
            var create = MessageBox.Show(this,
                L.T($"لا توجد قوالب بعد. هل تنشئ مجلد «{Vault.TemplatesFolderName}» مع قالب نموذجي تعدّله كما تشاء؟",
                    $"No templates yet. Create the \"{Vault.TemplatesFolderName}\" folder with a sample template you can edit?"),
                L.T("قوالب", "Templates"), MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1, L.MsgOptions);
            if (create != DialogResult.Yes) return;
            try
            {
                Directory.CreateDirectory(vault.TemplatesPath);
                var sample = vault.CreateNote(vault.TemplatesPath, L.T("ملاحظة عامة", "General note"), SampleTemplate);
                LoadTree();
                OpenNote(sample, announceOpen: false);
                FocusEditorFresh(L.T("أُنشئ قالب نموذجي، عدّله ثم أنشئ منه ملاحظاتك",
                                     "A sample template was created; edit it, then create notes from it"));
            }
            catch (Exception ex) { Msg(L.T("تعذّر إنشاء القالب: ", "Could not create the template: ") + ex.Message); }
            return;
        }

        using var picker = new ListPickForm(L.T("ملاحظة من قالب", "New note from template"),
                                            L.T("اختر القالب", "Choose a template"));
        foreach (var tpl in templates) picker.AddItem(vault.DisplayName(tpl), tpl);
        if (picker.ShowDialog(this) != DialogResult.OK || picker.Result is not string template) return;

        var name = InputBox.Show(this, L.T("ملاحظة من قالب", "New note from template"),
                                 L.T("اسم الملاحظة الجديدة:", "Name of the new note:"));
        if (name == null) return;

        CreateNoteFromTemplate(template, name, TargetFolder());
    }

    /// <summary>ينشئ ملاحظة بمحتوى قالب بعد ملء متغيّراته، ويفتحها عند موضع المؤشر المحدّد.</summary>
    void CreateNoteFromTemplate(string templatePath, string noteName, string folder)
    {
        string raw;
        try { raw = File.ReadAllText(templatePath); }
        catch (Exception ex) { Msg(L.T("تعذّر قراءة القالب: ", "Could not read the template: ") + ex.Message); return; }

        var now = DateTime.Now;
        var content = Vault.ApplyTemplate(raw, noteName, now,
                                          Settings.FormatTimestamp(settings.DateFormat, now), out int caret);
        content = content.Replace("\r\n", "\n").Replace("\n", "\r\n");

        string path;
        try { path = vault.CreateNote(folder, noteName, content); }
        catch (Exception ex) { Msg(L.T("تعذّر إنشاء الملاحظة: ", "Could not create the note: ") + ex.Message); return; }

        OpenNote(path, announceOpen: false);
        LoadTree();
        if (caret >= 0) editor.Select(Math.Min(caret, editor.TextLength), 0);
        else editor.Select(editor.TextLength, 0);
        editor.ScrollToCaret();
        FocusEditorFresh(L.T($"أُنشئت {vault.DisplayName(path)} من قالب {vault.DisplayName(templatePath)}",
                             $"Created {vault.DisplayName(path)} from template {vault.DisplayName(templatePath)}"));
    }

    void NewFolder()
    {
        var name = InputBox.Show(this, L.T("مجلد جديد", "New folder"), L.T("اسم المجلد الجديد:", "Name of the new folder:"));
        if (name == null) return;
        var path = Path.Combine(TargetFolder(), Vault.Sanitize(name));
        try { Directory.CreateDirectory(path); }
        catch (Exception ex) { Msg(L.T("تعذر إنشاء المجلد: ", "Could not create the folder: ") + ex.Message); return; }
        LoadTree();
        var node = FindNode(tree.Nodes, path);
        if (node != null) { tree.SelectedNode = node; tree.Focus(); }
        Announce(L.T($"أُنشئ المجلد {name}", $"Created folder {name}"));
    }

    void RenameSelected()
    {
        string? path = tree.SelectedNode?.Tag as string ?? currentNote;
        if (path == null || string.Equals(path, vault.Root, StringComparison.OrdinalIgnoreCase))
        {
            Announce(L.T("لا يوجد عنصر محدد لإعادة التسمية", "Nothing selected to rename"));
            return;
        }
        bool isFile = File.Exists(path);
        var oldName = isFile ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
        var newName = InputBox.Show(this, L.T("إعادة تسمية", "Rename"), L.T("الاسم الجديد:", "New name:"), oldName);
        if (newName == null || newName == oldName) return;
        newName = Vault.Sanitize(newName);
        // الملاحظة المقفلة تحتفظ بامتدادها المزدوج كي تبقى معروفة كملف مشفّر
        var extension = !isFile ? "" : NoteCrypto.IsEncrypted(path) ? NoteCrypto.Extension : ".md";
        var dest = Path.Combine(Path.GetDirectoryName(path)!, newName + extension);
        if (File.Exists(dest) || Directory.Exists(dest))
        {
            Msg(L.T("يوجد عنصر بهذا الاسم بالفعل.", "An item with this name already exists."));
            return;
        }
        try
        {
            SaveCurrent();
            if (isFile) File.Move(path, dest);
            else Directory.Move(path, dest);
        }
        catch (Exception ex) { Msg(L.T("تعذرت إعادة التسمية: ", "Could not rename: ") + ex.Message); return; }

        vault.RecordRename(path, dest);

        if (currentNote != null)
        {
            if (isFile && string.Equals(currentNote, path, StringComparison.OrdinalIgnoreCase))
                currentNote = dest;
            else if (!isFile && currentNote.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                currentNote = dest + currentNote[path.Length..];
            currentNoteStamp = StampOf(currentNote);   // المسار تغيّر، فتُجدَّد البصمة
        }

        // تحديث كل روابط [[الاسم القديم]] في القبو كي لا تنكسر بصمت
        int updatedLinks = isFile ? vault.UpdateLinks(oldName, newName) : 0;
        if (updatedLinks > 0 && currentNote != null && File.Exists(currentNote))
        {
            // الملاحظة المفتوحة قد تكون من الملفات المحدّثة على القرص — نعيد تحميلها بموضع المؤشر
            int caret = editor.SelectionStart;
            loading = true;
            editor.Text = File.ReadAllText(currentNote).Replace("\r\n", "\n").Replace("\n", "\r\n");
            loading = false;
            dirty = false;
            ResetHistory();
            editor.Select(Math.Min(caret, editor.TextLength), 0);
        }

        LoadTree();
        if (currentNote != null) Text = $"{vault.DisplayName(currentNote)} — {L.T("دفتري", "Daftari")}";
        Announce(updatedLinks > 0
            ? L.T($"تمت إعادة التسمية إلى {newName} وتحديث {updatedLinks} رابط يشير إليها",
                  $"Renamed to {newName} and updated {updatedLinks} links pointing to it")
            : L.T($"تمت إعادة التسمية إلى {newName}", $"Renamed to {newName}"));
    }

    void DeleteSelected()
    {
        if (tree.SelectedNode?.Tag is not string path ||
            string.Equals(path, vault.Root, StringComparison.OrdinalIgnoreCase))
        {
            Announce(L.T("لا يوجد عنصر محدد للحذف", "Nothing selected to delete"));
            return;
        }
        var name = tree.SelectedNode.Text;
        var kind = Directory.Exists(path) ? L.T("المجلد", "folder") : L.T("الملاحظة", "note");
        var answer = MessageBox.Show(this,
            L.T($"هل تريد نقل {kind} \"{name}\" إلى مجلد المحذوفات داخل القبو؟",
                $"Move the {kind} \"{name}\" to the trash folder inside the vault?"),
            L.T("تأكيد الحذف", "Confirm delete"), MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2, L.MsgOptions);
        if (answer != DialogResult.Yes) return;

        bool wasCurrent = currentNote != null &&
            (string.Equals(currentNote, path, StringComparison.OrdinalIgnoreCase) ||
             currentNote.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        if (wasCurrent) { dirty = false; currentNote = null; }

        try { vault.MoveToTrash(path); }
        catch (Exception ex) { Msg(L.T("تعذر الحذف: ", "Could not delete: ") + ex.Message); return; }

        if (wasCurrent)
        {
            loading = true;
            editor.Text = "";
            loading = false;
            ResetHistory();
            Text = L.T("دفتري", "Daftari");
        }
        LoadTree();
        tree.Focus();
        Announce(L.T($"نُقل {kind} {name} إلى المحذوفات", $"Moved {kind} {name} to trash"));
    }

    bool syncingTitle;

    /// <summary>
    /// يزامن اسم ملف الملاحظة مع عنوانها: إن كان السطر الأول عنواناً من المستوى الأول (# عنوان)
    /// ويختلف عن اسم الملف، يُعاد تسمية الملف وتُحدَّث كل الروابط المشيرة إليه.
    /// يقتصر على المستوى الأول تفادياً لتغييرات غير مقصودة، ويُستدعى عند الحفظ الصريح
    /// ومغادرة المحرر وإغلاق التطبيق — لا أثناء الكتابة.
    /// </summary>
    void SyncTitleToFileName(bool announceProblems)
    {
        if (!settings.SyncTitleToFileName) return;
        if (syncingTitle || loading || currentNote == null || !File.Exists(currentNote)) return;
        if (NoteCrypto.IsEncrypted(currentNote)) return;   // اسم الملاحظة المقفلة يُغيّر يدوياً فقط

        var lines = editor.Lines;
        if (lines.Length == 0) return;
        var first = lines[0].TrimStart();
        if (!first.StartsWith("# ")) return;               // المستوى الأول فقط، لا ## فأكثر
        var title = Vault.Sanitize(first[2..].Trim());
        if (title.Length == 0) return;

        var oldName = vault.DisplayName(currentNote);
        if (string.Equals(title, oldName, StringComparison.Ordinal)) return;

        var dest = Path.Combine(Path.GetDirectoryName(currentNote)!, title + ".md");
        if (File.Exists(dest) || Directory.Exists(dest))
        {
            // لا نضيف لاحقة رقمية هنا: اسم مختلف عن العنوان يعيد المحاولة كل مرة وينتج ملفات متكاثرة
            if (announceProblems)
                Announce(L.T($"يوجد عنصر باسم {title} بالفعل، لم تُعد تسمية الملف",
                             $"An item named {title} already exists; the file was not renamed"));
            return;
        }

        syncingTitle = true;
        try
        {
            SaveCurrent();                                  // ضمان كتابة المحتوى قبل النقل
            var oldPath = currentNote;
            File.Move(currentNote, dest);
            // هذه التسمية تقع بلا قصدٍ من المستخدم — تعديلُ سطر العنوان وحده يُطلقها —
            // فتسجيلها أهمّ ما في السجلّ: الاسم يتغيّر ولا شيء يعلن ذلك للاحقاً
            vault.RecordRename(oldPath, dest);
            currentNote = dest;
            currentNoteStamp = StampOf(dest);

            int updated = vault.UpdateLinks(oldName, title);
            if (updated > 0)
            {
                // قد تكون الملاحظة المفتوحة من الملفات المحدّثة على القرص
                int caret = editor.SelectionStart;
                loading = true;
                editor.Text = File.ReadAllText(currentNote).Replace("\r\n", "\n").Replace("\n", "\r\n");
                loading = false;
                dirty = false;
                currentNoteStamp = StampOf(currentNote);
                ResetHistory();
                editor.Select(Math.Min(caret, editor.TextLength), 0);
            }

            LoadTree();
            Text = $"{title} — {L.T("دفتري", "Daftari")}";
            Announce(updated > 0
                ? L.T($"صار اسم الملف {title} وحُدّث {updated} رابط",
                      $"File renamed to {title}; {updated} links updated")
                : L.T($"صار اسم الملف {title}", $"File renamed to {title}"));
        }
        catch (Exception ex)
        {
            if (announceProblems)
                Announce(L.T("تعذّرت مزامنة اسم الملف: ", "Could not sync the file name: ") + ex.Message);
        }
        finally { syncingTitle = false; }
    }

    // ---------- قفل الملاحظات الحساسة ----------

    /// <summary>
    /// يقفل الملاحظة المحددة بكلمة مرور: يشفّرها إلى ملف .md.enc ويحذف الأصل الواضح.
    /// الأصل لا يذهب إلى سلة المحذوفات عمداً — وإلا بقيت نسخة مقروءة داخل القبو.
    /// </summary>
    void LockSelectedNote()
    {
        string? path = tree.SelectedNode?.Tag as string ?? currentNote;
        if (path == null || !File.Exists(path))
        {
            Announce(L.T("لا توجد ملاحظة محددة", "No note selected"));
            return;
        }
        if (NoteCrypto.IsEncrypted(path)) { Announce(L.T("الملاحظة مقفلة بالفعل", "The note is already locked")); return; }

        if (!settings.EncryptionWarned)
        {
            var ack = MessageBox.Show(this,
                L.T("قفل الملاحظة يشفّرها بكلمة مرور لا يعرفها أحد سواك.\n\n" +
                    "• إن نسيت كلمة المرور فلا سبيل لاسترجاع الملاحظة إطلاقاً.\n" +
                    "• اسم الملف يبقى ظاهراً، فلا تضع سراً في العنوان.\n" +
                    "• لن تعمل معاينة HTML على الملاحظات المقفلة، ولن تظهر في البحث ما لم تفتحها.\n\n" +
                    "هل تريد المتابعة؟",
                    "Locking a note encrypts it with a password only you know.\n\n" +
                    "• If you forget the password the note cannot be recovered at all.\n" +
                    "• The file name stays visible, so do not put secrets in the title.\n" +
                    "• HTML preview is disabled for locked notes, and they stay out of search until opened.\n\n" +
                    "Continue?"),
                L.T("قفل الملاحظات", "Locking notes"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2, L.MsgOptions);
            if (ack != DialogResult.Yes) return;
            settings.EncryptionWarned = true;
            settings.Save();
        }

        using var dlg = new PasswordSetForm(vault.DisplayName(path));
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        bool isCurrent = string.Equals(path, currentNote, StringComparison.OrdinalIgnoreCase);
        if (isCurrent) SaveCurrent();

        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) { Msg(L.T("تعذّرت القراءة: ", "Could not read: ") + ex.Message); return; }

        var dest = path + ".enc";          // الاسم.md.enc
        try
        {
            if (File.Exists(dest)) { Msg(L.T("يوجد ملف مقفل بهذا الاسم بالفعل.", "A locked file with this name already exists.")); return; }
            var key = NoteCrypto.CreateKey(dlg.Password);
            File.WriteAllBytes(dest, NoteCrypto.Encrypt(text, key));

            // تحقق قاطع قبل حذف الأصل: نقرأ الملف المشفّر ونفك تشفيره بكلمة المرور نفسها.
            // لو أخفق أي شيء نُبقي الأصل ونحذف المشفّر — فلا تضيع ملاحظة أبداً.
            var written = File.ReadAllBytes(dest);
            if (NoteCrypto.Decrypt(written, NoteCrypto.DeriveKeyFor(written, dlg.Password)) != text)
                throw new CryptographicException("فشل التحقق من الملف المشفّر");

            File.Delete(path);             // حذف مباشر لا إلى السلة كي لا تبقى نسخة مقروءة
            sessionKeys[dest] = key;
            vault.SetUnlockedContent(dest, text);   // مفتاحها بيدنا، فتبقى في البحث والمهام حتى إقفال الجلسة
        }
        catch (Exception ex)
        {
            // الأصل ما زال سليماً: نزيل الملف المشفّر الناقص كي لا يبقى نصفَ عمل
            try { if (File.Exists(dest) && File.Exists(path)) File.Delete(dest); } catch { }
            Msg(L.T("تعذّر القفل ولم تتغيّر ملاحظتك: ", "Locking failed and your note is unchanged: ") + ex.Message);
            return;
        }

        if (isCurrent)
        {
            currentNote = dest;
            currentNoteStamp = StampOf(dest);
            Text = $"{vault.DisplayName(dest)} — {L.T("دفتري", "Daftari")}";
        }
        LoadTree();
        SelectNodeFor(dest);
        Announce(L.T($"قُفلت الملاحظة {vault.DisplayName(dest)}", $"Locked note {vault.DisplayName(dest)}"));
    }

    /// <summary>يزيل القفل عن ملاحظة مقفلة ويعيدها ملف Markdown عادياً بعد تأكيد.</summary>
    void UnlockSelectedNote()
    {
        string? path = tree.SelectedNode?.Tag as string ?? currentNote;
        if (path == null || !File.Exists(path) || !NoteCrypto.IsEncrypted(path))
        {
            Announce(L.T("اختر ملاحظة مقفلة أولاً", "Select a locked note first"));
            return;
        }
        var answer = MessageBox.Show(this,
            L.T($"إزالة القفل عن \"{vault.DisplayName(path)}\"؟ ستعود ملاحظة عادية يقرؤها أي برنامج.",
                $"Remove the lock from \"{vault.DisplayName(path)}\"? It becomes a normal note any program can read."),
            L.T("إزالة القفل", "Remove lock"), MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2, L.MsgOptions);
        if (answer != DialogResult.Yes) return;

        if (!TryReadNote(path, out string text)) return;   // يطلب كلمة المرور إن لزم

        var dest = path[..^NoteCrypto.Extension.Length] + ".md";
        try
        {
            if (File.Exists(dest)) { Msg(L.T("يوجد ملف بهذا الاسم بالفعل.", "A file with this name already exists.")); return; }
            File.WriteAllText(dest, text, new UTF8Encoding(false));
            File.Delete(path);
            if (sessionKeys.Remove(path, out var key)) key.Wipe();
            vault.ForgetUnlockedContent(path);   // لم تعد مقفلة: تُفهرس من ملفها العادي
        }
        catch (Exception ex) { Msg(L.T("تعذّرت إزالة القفل: ", "Could not remove the lock: ") + ex.Message); return; }

        if (string.Equals(path, currentNote, StringComparison.OrdinalIgnoreCase))
        {
            currentNote = dest;
            currentNoteStamp = StampOf(dest);
            Text = $"{vault.DisplayName(dest)} — {L.T("دفتري", "Daftari")}";
        }
        LoadTree();
        SelectNodeFor(dest);
        Announce(L.T($"أُزيل القفل عن {vault.DisplayName(dest)}", $"Lock removed from {vault.DisplayName(dest)}"));
    }

    /// <summary>يمحو مفاتيح الجلسة من الذاكرة فتُطلب كلمة المرور من جديد عند أي فتح.</summary>
    void LockAllSessions()
    {
        if (sessionKeys.Count == 0) { Announce(L.T("لا توجد ملاحظات مفتوحة بكلمة مرور", "No notes are unlocked")); return; }

        // إن كانت الملاحظة المفتوحة مقفلة نحفظها ثم نفرغ المحرر كي لا يبقى نصها ظاهراً
        bool currentLocked = currentNote != null && NoteCrypto.IsEncrypted(currentNote);
        if (currentLocked) SaveCurrent();

        int n = sessionKeys.Count;
        foreach (var k in sessionKeys.Values) k.Wipe();
        sessionKeys.Clear();
        vault.ForgetAllUnlocked();      // تخرج من البحث والمهام فوراً

        if (currentLocked)
        {
            loading = true;
            editor.Text = "";
            loading = false;
            dirty = false;
            currentNote = null;
            ResetHistory();
            Text = L.T("دفتري", "Daftari");
            UpdateCount();
        }
        Announce(L.T($"أُقفلت {n} ملاحظة، وسُتطلب كلمة المرور من جديد",
                     $"Locked {n} notes; the password will be asked again"));
    }

    void MoveSelected()
    {
        string? path = tree.SelectedNode?.Tag as string ?? currentNote;
        if (path == null || string.Equals(path, vault.Root, StringComparison.OrdinalIgnoreCase))
        {
            Announce(L.T("لا يوجد عنصر محدد للنقل", "Nothing selected to move"));
            return;
        }
        bool isFolder = Directory.Exists(path);
        var itemName = isFolder ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);

        using var picker = new FolderPickerForm(vault,
            L.T($"نقل \"{itemName}\" إلى مجلد", $"Move \"{itemName}\" to folder"),
            L.T("اختر مجلد الوجهة ثم اضغط Enter:", "Choose the destination folder, then press Enter:"),
            preselect: Path.GetDirectoryName(path));
        if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedFolder is not string dest) return;

        if (!vault.CanMoveInto(path, dest, out var reason))
        {
            Announce(reason == "same"
                ? L.T("العنصر موجود في هذا المجلد أصلاً", "The item is already in that folder")
                : L.T("لا يمكن نقل مجلد إلى داخل نفسه", "Cannot move a folder into itself"));
            return;
        }

        string newPath;
        try { newPath = vault.MoveTo(path, dest); }
        catch (Exception ex) { Msg(L.T("تعذّر النقل: ", "Could not move: ") + ex.Message); return; }

        // تحديث مسار الملاحظة المفتوحة إن كانت هي المنقولة أو داخل مجلد منقول
        if (currentNote != null)
        {
            if (!isFolder && string.Equals(currentNote, path, StringComparison.OrdinalIgnoreCase))
                currentNote = newPath;
            else if (isFolder && currentNote.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                currentNote = newPath + currentNote[path.Length..];
            currentNoteStamp = StampOf(currentNote);   // المسار تغيّر، فتُجدَّد البصمة
        }

        LoadTree();
        if (File.Exists(newPath)) SelectNodeFor(newPath);
        tree.Focus();
        var destName = string.Equals(dest, vault.Root, StringComparison.OrdinalIgnoreCase)
            ? L.T("جذر القبو", "the vault root") : Path.GetRelativePath(vault.Root, dest);
        Announce(L.T($"نُقل {itemName} إلى {destName}", $"Moved {itemName} to {destName}"));
    }

    void RevealSelected()
    {
        string? path = tree.SelectedNode?.Tag as string ?? currentNote;
        if (path == null || (!File.Exists(path) && !Directory.Exists(path)))
        {
            Announce(L.T("لا يوجد عنصر محدد", "Nothing selected"));
            return;
        }
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); }
        catch (Exception ex) { Msg(L.T("تعذّر الفتح: ", "Could not open: ") + ex.Message); }
    }

    /// <summary>
    /// ينسخ المسار الكامل للعنصر المحدد إلى الحافظة، فلا حاجة للمرور بمستكشف الملفات.
    /// يعلن الاسم وحده لا المسار كاملاً، لأنّ NVDA يقرأ المسارات الطويلة قراءةً مرهقة —
    /// والمنسوخ هو المسار الكامل على كل حال.
    /// </summary>
    void CopySelectedPath()
    {
        string? path = tree.SelectedNode?.Tag as string ?? currentNote;
        if (path == null || (!File.Exists(path) && !Directory.Exists(path)))
        {
            Announce(L.T("لا يوجد عنصر محدد", "Nothing selected"));
            return;
        }
        try
        {
            Clipboard.SetText(path);
            var name = Path.GetFileName(path);
            Announce(L.T($"نُسخ مسار {name} إلى الحافظة", $"Copied the path of {name} to the clipboard"));
        }
        catch { Announce(L.T("تعذر النسخ إلى الحافظة، أعد المحاولة", "Could not copy to the clipboard, try again")); }
    }

    void OpenTrash()
    {
        SaveCurrent();
        using var dlg = new TrashForm(vault);
        dlg.ShowDialog(this);
        if (dlg.Changed)
        {
            LoadTree();
            Announce(L.T("حُدّثت شجرة الملاحظات", "Notes tree refreshed"));
        }
    }

    /// <summary>يضغط مجلداً في ملف zip لمشاركته، إلى مكان يختاره المستخدم عبر نافذة حفظ قياسية.</summary>
    void ShareFolderZip(string folder)
    {
        if (!Directory.Exists(folder)) { Announce(L.T("لا يوجد مجلد محدد", "No folder selected")); return; }
        SaveCurrent();
        using var dlg = new SaveFileDialog
        {
            Title = L.T("مشاركة المجلد كـ zip", "Share folder as zip"),
            Filter = "Zip (*.zip)|*.zip",
            FileName = Vault.Sanitize(Path.GetFileName(folder)) + ".zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        // منع كتابة ملف الـ zip داخل المجلد الذي نضغطه (يفشل الضغط)
        var destFull = Path.GetFullPath(dlg.FileName);
        var folderFull = Path.GetFullPath(folder);
        if (destFull.StartsWith(folderFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            Msg(L.T("اختر مكاناً للملف المضغوط خارج المجلد نفسه.", "Choose a location for the zip outside the folder itself."));
            return;
        }
        try
        {
            if (File.Exists(dlg.FileName)) File.Delete(dlg.FileName);
            System.IO.Compression.ZipFile.CreateFromDirectory(folder, dlg.FileName,
                System.IO.Compression.CompressionLevel.Optimal, includeBaseDirectory: true);
            Announce(L.T($"أُنشئ الملف المضغوط: {Path.GetFileName(dlg.FileName)}",
                         $"Created zip: {Path.GetFileName(dlg.FileName)}"));
        }
        catch (Exception ex) { Msg(L.T("تعذّرت المشاركة: ", "Could not share: ") + ex.Message); }
    }

    // ---------- الروابط ----------

    /// <summary>يستخرج هدف رابط الويكي المحيط بمؤشر الكتابة إن وجد.</summary>
    string? LinkAtCaret()
    {
        var text = editor.Text;
        if (text.Length == 0) return null;
        int pos = Math.Min(editor.SelectionStart, text.Length - 1);
        int open = text.LastIndexOf("[[", pos, StringComparison.Ordinal);
        if (open < 0) return null;
        int close = text.IndexOf("]]", open + 2, StringComparison.Ordinal);
        if (close < 0 || editor.SelectionStart > close + 2) return null;
        var inner = text[(open + 2)..close];
        int cut = inner.IndexOfAny(new[] { '|', '#' });
        if (cut >= 0) inner = inner[..cut];
        inner = inner.Trim();
        return inner.Length > 0 ? inner : null;
    }

    void FollowLink()
    {
        var target = LinkAtCaret();
        if (target == null)
        {
            Announce(L.T("لا يوجد رابط عند مؤشر الكتابة. ضع المؤشر داخل رابط بين قوسين مزدوجين ثم أعد المحاولة.",
                         "No link at the caret. Place the caret inside a double-bracket link and try again."));
            return;
        }
        var path = vault.ResolveLink(target);
        bool created = false;
        if (path == null)
        {
            var answer = MessageBox.Show(this,
                L.T($"الملاحظة \"{target}\" غير موجودة. هل تريد إنشاءها؟", $"The note \"{target}\" does not exist. Create it?"),
                L.T("إنشاء ملاحظة", "Create note"), MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1, L.MsgOptions);
            if (answer != DialogResult.Yes) return;
            path = vault.CreateNote(vault.Root, target, $"# {target}\r\n\r\n");
            created = true;
        }
        OpenNote(path);
        if (created) LoadTree();
        FocusEditorFresh();
    }

    /// <summary>
    /// يُستدعى بعد كتابة [[ فيفتح منتقي الملاحظات، ويكمل الرابط باسم المختار مع القوسين الختاميين.
    /// الإلغاء يترك ما كُتب كما هو دون تدخّل.
    /// </summary>
    void CompleteWikiLink()
    {
        if (EditingLocked()) return;
        if (currentNote == null) return;
        int caret = editor.SelectionStart;
        // تأكيد أن ما قبل المؤشر قوسان فعلاً (قد يكون النص تغيّر قبل تنفيذ الطابور)
        if (caret < 2 || editor.Text[caret - 1] != '[' || editor.Text[caret - 2] != '[') return;

        var items = vault.AllNotes()
            .Where(p => !string.Equals(p, currentNote, StringComparison.OrdinalIgnoreCase))
            .Select(p => (vault.DisplayName(p), p));
        using var picker = new NotePickerForm(
            L.T("إكمال الرابط", "Complete the link"),
            L.T("اكتب جزءاً من اسم الملاحظة:", "Type part of the note name:"),
            items, allowCreate: true, insertMode: true);

        string? name = null;
        if (picker.ShowDialog(this) == DialogResult.OK)
            name = picker.SelectedPath != null ? vault.DisplayName(picker.SelectedPath) : picker.CreateName;

        if (name != null && name.Length > 0)
        {
            editor.Select(caret, 0);
            editor.SelectedText = name + "]]";
            FocusEditorFresh(L.T($"أُكمل الرابط إلى {name}", $"Link completed to {name}"));
        }
        else FocusEditorFresh();   // الإلغاء: نعيد التركيز فقط كي يواصل المستخدم الكتابة
    }

    /// <summary>يُستدعى بعد كتابة # وسط سطر فيعرض وسوم القبو لإكمال الوسم.</summary>
    void CompleteTag()
    {
        if (EditingLocked()) return;
        if (currentNote == null) return;
        int caret = editor.SelectionStart;
        if (caret < 1 || caret > editor.TextLength || editor.Text[caret - 1] != '#') return;

        SaveCurrent();
        var tags = vault.AllTags();
        if (tags.Count == 0) { Announce(L.T("لا توجد وسوم في القبو بعد", "No tags in the vault yet")); return; }

        using var picker = new NotePickerForm(
            L.T("إكمال الوسم", "Complete the tag"),
            L.T("اكتب جزءاً من الوسم:", "Type part of the tag:"),
            tags.Select(t => ($"{t.Key} ({t.Value.Count})", t.Key)),
            allowCreate: true, insertMode: true);

        string? tag = null;
        if (picker.ShowDialog(this) == DialogResult.OK)
            tag = picker.SelectedPath ?? picker.CreateName;
        if (tag == null || tag.Length == 0) { FocusEditorFresh(); return; }

        editor.Select(caret, 0);
        editor.SelectedText = tag.TrimStart('#');
        FocusEditorFresh(L.T($"أُكمل الوسم {tag}", $"Tag completed: {tag}"));
    }

    void InsertLink()
    {
        if (EditingLocked()) return;
        var items = vault.AllNotes().Select(p => (vault.DisplayName(p), p));
        using var picker = new NotePickerForm(L.T("إدراج رابط", "Insert link"),
            L.T("ابحث عن ملاحظة لإدراج رابط لها:", "Search for a note to link to:"), items, allowCreate: false);
        if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedPath == null) return;
        var name = vault.DisplayName(picker.SelectedPath);
        editor.SelectedText = $"[[{name}]]";
        FocusEditorFresh(L.T($"أُدرج رابط إلى {name}", $"Inserted a link to {name}"));
    }

    void QuickOpen()
    {
        var items = vault.AllNotes().Select(p => (vault.RelativeName(p), p));
        using var picker = new NotePickerForm(L.T("فتح ملاحظة", "Open note"),
            L.T("اكتب جزءاً من اسم الملاحظة:", "Type part of the note name:"), items, allowCreate: true);
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        if (picker.SelectedPath != null)
        {
            OpenNote(picker.SelectedPath);
            FocusEditorFresh();
        }
        else if (picker.CreateName != null)
        {
            var path = vault.CreateNote(vault.Root, picker.CreateName, $"# {picker.CreateName}\r\n\r\n");
            OpenNote(path, announceOpen: false);
            LoadTree();
            FocusEditorFresh(L.T($"أُنشئت الملاحظة {vault.DisplayName(path)}", $"Created note {vault.DisplayName(path)}"));
        }
    }

    void ShowBacklinks()
    {
        if (currentNote == null) { Announce(L.T("لا توجد ملاحظة مفتوحة", "No note is open")); return; }
        SaveCurrent();
        var linked = vault.Backlinks(currentNote).ToList();
        var unlinked = vault.UnlinkedMentions(currentNote).ToList();
        if (linked.Count == 0 && unlinked.Count == 0)
        {
            Announce(L.T("لا روابط واردة ولا إشارات لهذه الملاحظة", "No backlinks or mentions for this note"));
            return;
        }
        using var dlg = new BacklinksForm(vault, currentNote, linked, unlinked);
        var result = dlg.ShowDialog(this);
        if (result == DialogResult.OK && dlg.Selected is SearchHit hit)
        {
            OpenNote(hit.FilePath, hit.LineNumber);
            FocusEditorFresh();
        }
    }

    /// <summary>كل روابط [[...]] داخل الملاحظة الحالية، قابلة للفتح المباشر أو القفز إلى موضعها.</summary>
    void ShowOutgoingLinks()
    {
        if (currentNote == null) { Announce(L.T("لا توجد ملاحظة مفتوحة", "No note is open")); return; }
        SaveCurrent();
        var links = vault.OutgoingLinks(currentNote).ToList();
        if (links.Count == 0)
        {
            Announce(L.T("لا توجد روابط صادرة من هذه الملاحظة", "This note has no outgoing links"));
            return;
        }
        using var dlg = new ListPickForm(
            L.T($"الروابط الصادرة من {vault.DisplayName(currentNote)} ({links.Count})",
                $"Outgoing links from {vault.DisplayName(currentNote)} ({links.Count})"),
            L.T("قائمة الروابط الصادرة", "Outgoing links list"));
        foreach (var (target, line, path) in links)
            dlg.AddItem(path != null
                ? L.T($"{target} — السطر {line + 1}", $"{target} — line {line + 1}")
                : L.T($"{target} — السطر {line + 1} — ملاحظة غير موجودة",
                      $"{target} — line {line + 1} — note does not exist"),
                (target, line, path));

        if (dlg.ShowDialog(this) != DialogResult.OK ||
            dlg.Result is not ValueTuple<string, int, string?> chosen) return;
        var (chosenTarget, chosenLine, chosenPath) = chosen;

        if (chosenPath != null)
        {
            OpenNote(chosenPath);
            FocusEditorFresh();
            return;
        }
        // الهدف غير موجود: نعرض إنشاءه، وإلا نكتفي بالقفز إلى موضع الرابط في الملاحظة الحالية
        var answer = MessageBox.Show(this,
            L.T($"الملاحظة \"{chosenTarget}\" غير موجودة. هل تريد إنشاءها؟",
                $"The note \"{chosenTarget}\" does not exist. Create it?"),
            L.T("إنشاء ملاحظة", "Create note"), MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button1, L.MsgOptions);
        if (answer == DialogResult.Yes)
        {
            var created = vault.CreateNote(vault.Root, chosenTarget, $"# {chosenTarget}\r\n\r\n");
            OpenNote(created);
            LoadTree();
        }
        else
        {
            editor.Select(LineStartIndex(editor.Text, chosenLine), 0);
            editor.ScrollToCaret();
        }
        FocusEditorFresh();
    }

    // ---------- التنقل داخل الملاحظة ----------

    /// <summary>فهرس أول حرف في السطر المنطقي المعطى، بمعزل عن الالتفاف البصري للأسطر الطويلة.</summary>
    static int LineStartIndex(string text, int line)
    {
        int idx = 0;
        while (line-- > 0)
        {
            int nl = text.IndexOf('\n', idx);
            if (nl < 0) return text.Length;
            idx = nl + 1;
        }
        return idx;
    }

    /// <summary>رقم السطر المنطقي الذي يقع فيه الفهرس المعطى.</summary>
    static int LineFromIndex(string text, int index)
    {
        int count = 0;
        int limit = Math.Min(index, text.Length);
        for (int i = 0; i < limit; i++)
            if (text[i] == '\n') count++;
        return count;
    }

    static bool IsBlankLine(string s) => s.Trim().Length == 0;

    /// <summary>
    /// يحسب فهرس بداية الفقرة التالية أو السابقة انطلاقاً من فهرس معيّن، دون تحريك المؤشر.
    /// كل صف جدول يُعامل فقرةً مستقلة كي يتنقل المستخدم بين الصفوف، وصفوف الفواصل (---) تُتخطى.
    /// </summary>
    (int Index, bool AtBoundary) ParagraphTarget(string text, string[] lines, int fromIndex, bool down)
    {
        int line = Math.Min(LineFromIndex(text, fromIndex), lines.Length - 1);
        static bool Skip(string s) => IsBlankLine(s) || IsSeparatorRow(s);

        if (down)
        {
            int i = line;
            if (IsTableLine(lines[i])) i++;                          // صف الجدول وحدة واحدة
            else while (i < lines.Length && !Skip(lines[i]) && !IsTableLine(lines[i])) i++;
            while (i < lines.Length && Skip(lines[i])) i++;          // تخطي الفراغات والفواصل
            if (i >= lines.Length) return (text.Length, true);
            return (LineStartIndex(text, i), false);
        }
        else
        {
            int i = line;
            while (i > 0 && Skip(lines[i])) i--;                     // الخروج من الفراغات
            if (!IsTableLine(lines[i]))
                while (i > 0 && !Skip(lines[i - 1]) && !IsTableLine(lines[i - 1])) i--; // بداية الفقرة الحالية
            int start = LineStartIndex(text, i);
            if (start >= fromIndex)
            {
                // المؤشر في بداية الوحدة أصلاً، فالهدف هو الوحدة السابقة
                int j = i - 1;
                while (j >= 0 && Skip(lines[j])) j--;
                if (j < 0) return (0, true);
                if (!IsTableLine(lines[j]))
                    while (j > 0 && !Skip(lines[j - 1]) && !IsTableLine(lines[j - 1])) j--;
                return (LineStartIndex(text, j), false);
            }
            return (start, false);
        }
    }

    /// <summary>يجهّز نص سطر للنطق: صفوف الجداول تُقرأ كخلايا مفصولة بفواصل بدل أعواد |.</summary>
    static string LineForSpeech(string line)
    {
        if (!IsTableLine(line)) return line;
        var cells = SplitTableRow(line).Where(c => c.Length > 0).ToArray();
        return cells.Length > 0
            ? string.Join(L.T("، ", ", "), cells)
            : L.T("صف فارغ", "Empty row");
    }

    /// <summary>ينقل مؤشر الكتابة إلى بداية الفقرة التالية أو السابقة (الفقرات تفصلها أسطر فارغة).</summary>
    void MoveByParagraph(bool down)
    {
        var lines = editor.Lines;
        if (lines.Length == 0) return;
        var text = editor.Text;
        var (target, boundary) = ParagraphTarget(text, lines, editor.SelectionStart, down);
        editor.Select(target, 0);
        editor.ScrollToCaret();
        if (boundary)
        {
            Announce(down
                ? L.T("نهاية الملاحظة", "End of note")
                : IsBlankLine(lines[0])
                    ? L.T("بداية الملاحظة", "Start of note")
                    : L.T($"بداية الملاحظة. {LineForSpeech(lines[0])}", $"Start of note. {LineForSpeech(lines[0])}"));
            return;
        }
        // نعلن الفقرة الهدف بأنفسنا في كل انتقال: قراءة NVDA التلقائية بعد التحريك
        // البرمجي للمؤشر غير موثوقة (كانت تصمت عند السطر الأول والفقرة الأخيرة)
        int targetLine = Math.Min(LineFromIndex(text, target), lines.Length - 1);
        Announce(LineForSpeech(lines[targetLine]));
    }

    int selectionAnchor = -1;

    /// <summary>يوسّع التحديد أو يقلّصه حتى حدود الفقرة التالية أو السابقة (Ctrl+Shift+سهم).</summary>
    void SelectByParagraph(bool down)
    {
        var lines = editor.Lines;
        if (lines.Length == 0) return;
        var text = editor.Text;
        int selStart = editor.SelectionStart, selLen = editor.SelectionLength;

        // نقطة الارتكاز: المؤشر إن لم يكن هناك تحديد، وإلا الطرف الثابت من التحديد الحالي
        int anchor = selLen == 0 ? selStart
            : (selectionAnchor == selStart || selectionAnchor == selStart + selLen) ? selectionAnchor
            : selStart;
        int activeEnd = anchor == selStart && selLen > 0 ? selStart + selLen : selStart;

        var (target, _) = ParagraphTarget(text, lines, activeEnd, down);
        selectionAnchor = anchor;
        editor.Select(Math.Min(anchor, target), Math.Abs(target - anchor));
        editor.ScrollToCaret();
    }

    /// <summary>يقفز إلى العنوان التالي أو السابق في المحرر ويعلنه — بديل طي الأقسام داخل المحرر.</summary>
    void JumpHeading(bool down)
    {
        var lines = editor.Lines;
        if (lines.Length == 0) return;
        var text = editor.Text;
        int cur = Math.Min(LineFromIndex(text, editor.SelectionStart), lines.Length - 1);

        if (down)
        {
            for (int i = cur + 1; i < lines.Length; i++)
                if (lines[i].TrimStart().StartsWith('#')) { GoTo(i); return; }
            Announce(L.T("لا توجد عناوين تالية", "No next heading"));
        }
        else
        {
            for (int i = cur - 1; i >= 0; i--)
                if (lines[i].TrimStart().StartsWith('#')) { GoTo(i); return; }
            Announce(L.T("لا توجد عناوين سابقة", "No previous heading"));
        }

        void GoTo(int line)
        {
            editor.Select(LineStartIndex(text, line), 0);
            editor.ScrollToCaret();
            Announce(lines[line].TrimStart('#', ' ', '\t'));
        }
    }

    void ShowHeadings()
    {
        if (currentNote == null) { Announce(L.T("لا توجد ملاحظة مفتوحة", "No note is open")); return; }
        var lines = editor.Lines;
        using var dlg = new ListPickForm(L.T("عناوين الملاحظة", "Note headings"), L.T("قائمة العناوين", "Heading list"));
        for (int i = 0; i < lines.Length; i++)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith('#'))
            {
                int level = t.TakeWhile(c => c == '#').Count();
                var title = t.TrimStart('#').Trim();
                if (title.Length > 0)
                    dlg.AddItem(L.T($"{title} (مستوى {level}، السطر {i + 1})", $"{title} (level {level}, line {i + 1})"), i);
            }
        }
        if (dlg.Count == 0) { Announce(L.T("لا توجد عناوين في هذه الملاحظة", "No headings in this note")); return; }
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Result is int line)
        {
            editor.Select(LineStartIndex(editor.Text, line), 0);
            editor.ScrollToCaret();
            FocusEditorFresh();
        }
    }

    void ShowTags()
    {
        SaveCurrent();
        var tags = vault.AllTags();
        if (tags.Count == 0)
        {
            Announce(L.T("لا توجد وسوم في القبو. اكتب #وسم داخل أي ملاحظة.", "No tags in the vault. Write #tag inside any note."));
            return;
        }
        using var dlg = new TagsForm(vault, tags);
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.SelectedNote != null)
        {
            OpenNote(dlg.SelectedNote);
            FocusEditorFresh();
        }
    }

    void OpenDailyNote()
    {
        var folder = Path.Combine(vault.Root, "اليوميات");
        Directory.CreateDirectory(folder);
        var name = DateTime.Now.ToString("yyyy-MM-dd");
        var path = Path.Combine(folder, name + ".md");
        bool created = !File.Exists(path);
        if (created)
        {
            // قالب اليوميات إن وُجد (قوالب/يومية)، وإلا عنوان بسيط بالتاريخ
            var template = vault.DailyTemplate();
            string content = $"# {name}\r\n\r\n";
            if (template != null)
            {
                try
                {
                    var now = DateTime.Now;
                    content = Vault.ApplyTemplate(File.ReadAllText(template), name, now,
                                                  Settings.FormatTimestamp(settings.DateFormat, now), out _)
                                   .Replace("\r\n", "\n").Replace("\n", "\r\n");
                }
                catch { }
            }
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }
        OpenNote(path);
        editor.SelectionStart = editor.TextLength;
        editor.Focus();
        if (created) LoadTree();
    }

    void SearchVault()
    {
        SaveCurrent();
        using var dlg = new VaultSearchForm(vault);
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Selected is SearchHit hit)
        {
            OpenNote(hit.FilePath, hit.LineNumber);
            FocusEditorFresh();
        }
    }

    void FindInNote()
    {
        var q = InputBox.Show(this, L.T("بحث في الملاحظة", "Find in note"), L.T("البحث عن:", "Find:"), lastFind);
        if (q == null) return;
        lastFind = q;
        FindNext();
        FocusEditorFresh(); // بعد إغلاق حوار البحث قد يفقد NVDA تتبع المحرر
    }

    void FindNext()
    {
        if (lastFind.Length == 0) { FindInNote(); return; }
        var text = editor.Text;
        int start = editor.SelectionStart + editor.SelectionLength;
        int idx = text.IndexOf(lastFind, Math.Min(start, text.Length), StringComparison.CurrentCultureIgnoreCase);
        if (idx < 0) idx = text.IndexOf(lastFind, 0, StringComparison.CurrentCultureIgnoreCase);
        if (idx < 0)
        {
            Announce(L.T($"لم يتم العثور على \"{lastFind}\"", $"\"{lastFind}\" not found"));
            return;
        }
        editor.SelectionStart = idx;
        editor.SelectionLength = lastFind.Length;
        editor.ScrollToCaret();
        editor.Focus();
        Announce(L.T($"عُثر عليه في السطر {LineFromIndex(text, idx) + 1}", $"Found at line {LineFromIndex(text, idx) + 1}"));
    }

    /// <summary>البحث والاستبدال داخل الملاحظة الحالية، مع إعلان عدد الاستبدالات.</summary>
    void ReplaceInNote()
    {
        if (EditingLocked()) return;
        if (currentNote == null) { Announce(L.T("لا توجد ملاحظة مفتوحة", "No note is open")); return; }
        using var dlg = new ReplaceForm(lastFind, ReplaceNextOccurrence, ReplaceAllOccurrences);
        dlg.ShowDialog(this);
        if (dlg.LastFind.Length > 0) lastFind = dlg.LastFind;
        FocusEditorFresh();
    }

    bool ReplaceNextOccurrence(string find, string replacement)
    {
        var text = editor.Text;
        int start = Math.Min(editor.SelectionStart + editor.SelectionLength, text.Length);
        int idx = text.IndexOf(find, start, StringComparison.CurrentCultureIgnoreCase);
        if (idx < 0) idx = text.IndexOf(find, 0, StringComparison.CurrentCultureIgnoreCase);  // لفّ من البداية
        if (idx < 0) return false;
        editor.Select(idx, find.Length);
        editor.SelectedText = replacement;      // يمر بسجل التراجع كأي تعديل
        editor.Select(idx, replacement.Length);
        editor.ScrollToCaret();
        return true;
    }

    int ReplaceAllOccurrences(string find, string replacement)
    {
        var updated = Vault.ReplaceAllOccurrences(editor.Text, find, replacement, out int count);
        if (count == 0) return 0;

        // الاستبدال دفعة واحدة عبر التحديد كي يكون خطوة تراجع واحدة
        int caret = editor.SelectionStart;
        editor.SelectAll();
        editor.SelectedText = updated;
        editor.Select(Math.Min(caret, editor.TextLength), 0);
        editor.ScrollToCaret();
        return count;
    }

    // ---------- وضع القراءة ----------

    /// <summary>
    /// يبدّل بين وضع القراءة ووضع التحرير. <c>ReadOnly</c> الأصلي يُبقي التحديد والنسخ
    /// والتنقّل، ويعلن NVDA بنفسه «للقراءة فقط» عند دخول الحقل. لكنه يمنع لوحة المفاتيح
    /// وحدها، فالأوامر التي تكتب برمجياً محروسةٌ عند مداخلها بـ<see cref="EditingLocked"/>.
    /// </summary>
    void ToggleReadOnly()
    {
        readOnlyMode = !readOnlyMode;
        readOnlySnapshot = editor.Text;
        editor.ReadOnly = readOnlyMode;
        if (readOnlyItem != null) readOnlyItem.Checked = readOnlyMode;
        Announce(readOnlyMode
            ? L.T("وضع القراءة: التحرير مقفل، والتحديد والنسخ متاحان",
                  "Reading mode: editing is locked, selecting and copying still work")
            : L.T("وضع التحرير", "Editing mode"));
    }

    /// <summary>
    /// حارسُ مدخل كل أمرٍ يكتب في المحرّر. في وضع القراءة يعلن ويمنع — ولا يفتح حتى
    /// نافذة الجدول أو المنتقي، كي لا يملأها المستخدم ثم تُرفض.
    /// </summary>
    bool EditingLocked()
    {
        if (!readOnlyMode) return false;
        Announce(L.T("الملاحظة للقراءة فقط — F9 للتحرير", "The note is read-only — F9 to edit"));
        return true;
    }

    /// <summary>تنبيهٌ عند محاولة الكتابة، مرّةً كل ثلاث ثوانٍ لا عند كل ضغطة.</summary>
    void NoticeReadOnly()
    {
        if ((DateTime.UtcNow - lastReadOnlyNotice).TotalSeconds < 3) return;
        lastReadOnlyNotice = DateTime.UtcNow;
        Announce(L.T("الملاحظة للقراءة فقط — F9 للتحرير", "The note is read-only — F9 to edit"));
    }

    /// <summary>
    /// شبكة الأمان: يعيد النصّ إلى لقطة وضع القراءة إن تغيّر بغير تحميل. الإعادة نفسها
    /// تمرّ بعلامة <c>loading</c>، فلا تُحتسب تعديلاً ولا تدخل سجلّ التراجع.
    /// </summary>
    void RestoreReadOnlySnapshot()
    {
        if (editor.Text == readOnlySnapshot) return;
        int caret = editor.SelectionStart;
        loading = true;
        editor.Text = readOnlySnapshot;
        loading = false;
        editor.Select(Math.Min(caret, editor.TextLength), 0);
        NoticeReadOnly();
    }

    // ---------- التراجع والإعادة ----------

    void ResetHistory()
    {
        undoStack.Clear();
        redoStack.Clear();
        lastText = editor.Text;
        editBurst = false;
        burstTimer.Stop();
    }

    void Undo()
    {
        if (EditingLocked()) return;
        if (undoStack.Count == 0) { Announce(L.T("لا شيء للتراجع عنه", "Nothing to undo")); return; }
        var (text, caret) = undoStack[^1];
        undoStack.RemoveAt(undoStack.Count - 1);
        redoStack.Add((editor.Text, editor.SelectionStart));
        ApplyHistory(text, caret, L.T("تراجع", "Undo"));
    }

    void Redo()
    {
        if (EditingLocked()) return;
        if (redoStack.Count == 0) { Announce(L.T("لا شيء للإعادة", "Nothing to redo")); return; }
        var (text, caret) = redoStack[^1];
        redoStack.RemoveAt(redoStack.Count - 1);
        undoStack.Add((editor.Text, editor.SelectionStart));
        ApplyHistory(text, caret, L.T("إعادة", "Redo"));
    }

    void ApplyHistory(string text, int caret, string action)
    {
        applyingHistory = true;
        editor.Text = text;
        applyingHistory = false;
        lastText = text;
        editBurst = false;
        burstTimer.Stop();
        int pos = Math.Min(caret, text.Length);
        editor.Select(pos, 0);
        editor.ScrollToCaret();
        editor.Focus();
        // نُتبع الإعلان بنص السطر الحالي ليعرف المستخدم أين استقر النص
        var lines = editor.Lines;
        int line = lines.Length == 0 ? -1 : Math.Min(LineFromIndex(text, pos), lines.Length - 1);
        Announce(line >= 0 && !IsBlankLine(lines[line]) ? $"{action}. {lines[line]}" : action);
    }

    // ---------- أدوات ----------

    /// <summary>يعلن الموضع الحالي: اسم الملاحظة، القسم، رقم السطر، وعدد الكلمات.</summary>
    void AnnounceWhereAmI()
    {
        if (currentNote == null) { Announce(L.T("لا توجد ملاحظة مفتوحة", "No note is open")); return; }
        var text = editor.Text;
        var lines = editor.Lines;
        int line = LineFromIndex(text, editor.SelectionStart);

        string? section = null;
        for (int i = Math.Min(line, lines.Length - 1); i >= 0; i--)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith('#')) { section = t.TrimStart('#').Trim(); break; }
        }

        int words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        var parts = new List<string> { L.T($"الملاحظة: {vault.DisplayName(currentNote)}", $"Note: {vault.DisplayName(currentNote)}") };
        if (section != null) parts.Add(L.T($"القسم: {section}", $"Section: {section}"));
        parts.Add(L.T($"السطر {line + 1} من {lines.Length}", $"Line {line + 1} of {lines.Length}"));
        parts.Add(L.T($"الكلمات: {words}", $"Words: {words}"));
        Announce(string.Join(L.T("، ", ", "), parts));
    }

    /// <summary>يعود إلى الملاحظة السابقة مباشرة — تنقّل ذهاب وإياب بين ملاحظتين تعمل عليهما.</summary>
    void ToggleLastNote()
    {
        var prev = settings.RecentNotes.FirstOrDefault(p =>
            !string.Equals(p, currentNote, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(p) &&
            p.StartsWith(vault.Root, StringComparison.OrdinalIgnoreCase));
        if (prev == null) { Announce(L.T("لا توجد ملاحظة سابقة", "No previous note")); return; }
        OpenNote(prev);
        editor.Focus();
    }

    /// <summary>الملاحظات مرتّبةً بالأحدث تعديلاً — لاستئناف العمل حيث توقّف.</summary>
    void ShowRecentlyModified()
    {
        SaveCurrent();
        var notes = vault.RecentlyModified(30).ToList();
        if (notes.Count == 0) { Announce(L.T("لا توجد ملاحظات", "No notes")); return; }
        using var dlg = new ListPickForm(L.T("المعدّلة حديثاً", "Recently modified"),
                                         L.T("قائمة الملاحظات بالأحدث تعديلاً", "Notes by last modified"));
        foreach (var p in notes)
        {
            DateTime when;
            try { when = File.GetLastWriteTime(p); } catch { when = DateTime.MinValue; }
            var locked = NoteCrypto.IsEncrypted(p) ? L.T(" (مقفلة)", " (locked)") : "";
            dlg.AddItem($"{vault.RelativeName(p)}{locked} — {when:yyyy-MM-dd HH:mm}", p);
        }
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Result is string path)
        {
            OpenNote(path);
            FocusEditorFresh();
        }
    }

    /// <summary>يثبّت الملاحظة المحددة أو يلغي تثبيتها — وصول فوري إلى ملاحظاتك المحورية.</summary>
    void TogglePinned()
    {
        string? path = tree.SelectedNode?.Tag as string ?? currentNote;
        if (path == null || !File.Exists(path)) { Announce(L.T("لا توجد ملاحظة محددة", "No note selected")); return; }

        if (settings.Pinned.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) > 0)
            Announce(L.T($"أُلغي تثبيت {vault.DisplayName(path)}", $"Unpinned {vault.DisplayName(path)}"));
        else
        {
            settings.Pinned.Add(path);
            Announce(L.T($"ثُبّتت {vault.DisplayName(path)}", $"Pinned {vault.DisplayName(path)}"));
        }
        settings.Save();
    }

    void ShowPinned()
    {
        var pinned = settings.Pinned
            .Where(p => File.Exists(p) && p.StartsWith(vault.Root, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (pinned.Count == 0)
        {
            Announce(L.T("لا توجد ملاحظات مثبّتة. ثبّت ملاحظة من قائمة انتقال أو قائمة السياق.",
                         "No pinned notes. Pin one from the Navigate menu or the context menu."));
            return;
        }
        using var dlg = new ListPickForm(L.T("الملاحظات المثبّتة", "Pinned notes"),
                                         L.T("قائمة الملاحظات المثبّتة", "Pinned notes list"));
        foreach (var p in pinned)
        {
            var locked = NoteCrypto.IsEncrypted(p) ? L.T(" (مقفلة)", " (locked)") : "";
            dlg.AddItem(vault.RelativeName(p) + locked, p);
        }
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Result is string path)
        {
            OpenNote(path);
            FocusEditorFresh();
        }
    }

    void ShowRecent()
    {
        var recent = settings.RecentNotes
            .Where(p => File.Exists(p) && p.StartsWith(vault.Root, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (recent.Count == 0) { Announce(L.T("لا توجد ملاحظات حديثة", "No recent notes")); return; }
        using var dlg = new ListPickForm(L.T("الملاحظات الأخيرة", "Recent notes"), L.T("قائمة الملاحظات الأخيرة", "Recent notes list"));
        foreach (var p in recent)
            dlg.AddItem(vault.RelativeName(p), p);
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Result is string path)
        {
            OpenNote(path);
            FocusEditorFresh();
        }
    }

    /// <summary>
    /// يدرج كتلة كود بأسوارها الثلاثية دون أن يكتب المستخدم علامة ` بنفسه —
    /// عسيرة على لوحة المفاتيح العربية وفوضوية وسط نص يميني الاتجاه.
    /// إن كان هناك نص محدد يُلَفّ داخل الكتلة مباشرة.
    /// </summary>
    void InsertCodeBlock()
    {
        if (EditingLocked()) return;
        if (currentNote == null) { Announce(L.T("لا توجد ملاحظة مفتوحة", "No note is open")); return; }
        var lang = InputBox.Show(this,
            L.T("كتلة كود", "Code block"),
            L.T("لغة الكود (مثل python أو csharp — اتركها فارغة إن لم تهم):",
                "Code language (like python or csharp — leave empty if not needed):"),
            "", allowEmpty: true);
        if (lang == null) return; // أُلغي الحوار

        var text = editor.Text;
        int caret = editor.SelectionStart;
        var selected = editor.SelectedText;
        bool atLineStart = caret == 0 || (caret > 0 && caret <= text.Length && text[caret - 1] == '\n');
        var prefix = (atLineStart ? "" : "\r\n") + "```" + lang + "\r\n";

        if (selected.Length > 0)
        {
            var body = selected.EndsWith("\r\n") ? selected : selected + "\r\n";
            editor.SelectedText = prefix + body + "```\r\n";
            Announce(L.T("لُفّ النص المحدد داخل كتلة كود", "Wrapped the selection in a code block"));
        }
        else
        {
            editor.SelectedText = prefix + "\r\n```\r\n";
            // نعيد المؤشر إلى السطر الفارغ بين السورين ليكتب الكود مباشرة
            editor.Select(caret + prefix.Length, 0);
            Announce(L.T("أُدرجت كتلة كود، اكتب الكود الآن", "Code block inserted, type the code now"));
        }
        FocusEditorFresh();
    }

    /// <summary>
    /// يقلب حالة المهمة عند مؤشر الكتابة، ويحوّل السطر العادي إلى مهمة مفتوحة —
    /// فتُنشأ المهام وتُنجز بالاختصار نفسه دون كتابة الأقواس يدوياً.
    /// </summary>
    void ToggleTaskAtCaret()
    {
        if (EditingLocked()) return;
        if (currentNote == null) { Announce(L.T("لا توجد ملاحظة مفتوحة", "No note is open")); return; }
        var text = editor.Text;
        var lines = editor.Lines;
        if (lines.Length == 0) { Announce(L.T("الملاحظة فارغة", "The note is empty")); return; }

        int lineIndex = Math.Min(LineFromIndex(text, editor.SelectionStart), lines.Length - 1);
        var original = lines[lineIndex];
        var updated = Vault.ToggleTaskLine(original, out bool isDone);
        if (updated == original) return;

        int start = LineStartIndex(text, lineIndex);
        int caretInLine = Math.Max(0, editor.SelectionStart - start);
        editor.Select(start, original.Length);
        editor.SelectedText = updated;
        // نحافظ على موضع المؤشر داخل السطر بعد تغيّر طوله
        int shift = updated.Length - original.Length;
        editor.Select(Math.Min(start + Math.Max(0, caretInLine + shift), editor.TextLength), 0);
        editor.ScrollToCaret();

        var body = updated.TrimStart();
        Announce(isDone
            ? L.T($"أُنجزت المهمة: {body}", $"Task completed: {body}")
            : L.T($"مهمة مفتوحة: {body}", $"Open task: {body}"));
    }

    /// <summary>كل مهام القبو المفتوحة في قائمة واحدة، مع فتحها أو إنجازها من مكانها.</summary>
    void ShowTasks()
    {
        SaveCurrent();                     // كي لا تتعارض تعديلات المحرر مع الكتابة على القرص
        using var dlg = new TasksForm(vault);
        var result = dlg.ShowDialog(this);
        if (dlg.Changed) RefreshIfChangedExternally();   // الملاحظة المفتوحة قد تكون تغيّرت
        if (result == DialogResult.OK && dlg.Selected is TaskItem t)
        {
            OpenNote(t.FilePath, t.LineNumber);
            FocusEditorFresh();
        }
        else if (dlg.Changed) FocusEditorFresh();
    }

    void InsertTimestamp()
    {
        if (EditingLocked()) return;
        if (currentNote == null) { Announce(L.T("لا توجد ملاحظة مفتوحة", "No note is open")); return; }
        var stamp = Settings.FormatTimestamp(settings.DateFormat, DateTime.Now);
        editor.SelectedText = stamp;
        editor.Focus();
        Announce(L.T($"أُدرج: {stamp}", $"Inserted: {stamp}"));
    }

    void CopyNote()
    {
        if (currentNote == null || editor.TextLength == 0) { Announce(L.T("لا يوجد نص للنسخ", "No text to copy")); return; }
        try
        {
            Clipboard.SetText(editor.Text);
            Announce(L.T("نُسخت الملاحظة كاملة إلى الحافظة", "Copied the entire note to the clipboard"));
        }
        catch { Announce(L.T("تعذر النسخ إلى الحافظة، أعد المحاولة", "Could not copy to the clipboard, try again")); }
    }

    /// <summary>
    /// يحوّل الملاحظة إلى HTML ويفتحها في المتصفح، حيث يقرأ NVDA العناوين والقوائم
    /// دلالياً، وكل قسم قابل للطي والتوسيع كما في Apple Notes.
    /// </summary>
    void PreviewHtml()
    {
        if (currentNote == null) { Announce(L.T("لا توجد ملاحظة مفتوحة", "No note is open")); return; }
        // المعاينة تكتب ملفاً مؤقتاً غير مشفّر على القرص، فتُمنع على الملاحظات المقفلة
        if (NoteCrypto.IsEncrypted(currentNote))
        {
            Msg(L.T("المعاينة معطّلة للملاحظات المقفلة، لأنها تكتب نسخة غير مشفّرة مؤقتة على القرص.",
                    "Preview is disabled for locked notes because it writes a temporary unencrypted copy to disk."));
            return;
        }
        SaveCurrent();
        var name = vault.DisplayName(currentNote);

        var html = BuildNoteHtml(name, editor.Text);
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "Daftari");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, Vault.Sanitize(name) + ".html");
            File.WriteAllText(file, html, new UTF8Encoding(false));
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            Announce(L.T("فُتحت المعاينة في المتصفح", "Preview opened in the browser"));
        }
        catch (Exception ex) { Msg(L.T("تعذر فتح المعاينة: ", "Could not open the preview: ") + ex.Message); }
    }

    /// <summary>يبني صفحة HTML كاملة من ملاحظة Markdown — تُستعمل للمعاينة وللتصدير.</summary>
    static string BuildNoteHtml(string name, string markdown)
    {
        // روابط الويكي ليست جزءاً من Markdown القياسي، فنعرضها كنص بارز
        var md = Regex.Replace(markdown, @"\[\[([^\]\|#]+)(?:[#|][^\]]*)?\]\]", "**$1**");
        // DisableHtml: وسوم HTML خام داخل الملاحظات تُعرض نصاً ولا تُنفذ —
        // يمنع حقن سكربتات من ملاحظة واردة من قبو شخص آخر
        var pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml().Build();
        var body = MakeCollapsible(Markdown.ToHtml(md, pipeline));

        var dir1 = L.En ? "ltr" : "rtl";
        var lang = L.En ? "en" : "ar";
        return $$"""
            <!DOCTYPE html>
            <html dir="{{dir1}}" lang="{{lang}}">
            <head>
            <meta charset="utf-8">
            <title>{{WebUtility.HtmlEncode(name)}}</title>
            <style>
            body { font-family: 'Segoe UI', sans-serif; font-size: 18px; line-height: 1.9; max-width: 46em; margin: 2em auto; padding: 0 1em; color: #1f2937; }
            /* كل فقرة تختار اتجاهها تلقائياً من محتواها: العربية يميناً والإنجليزية يساراً */
            p, li, blockquote, h1, h2, h3, h4, h5, h6, td, th { unicode-bidi: plaintext; text-align: start; }
            code, pre { direction: ltr; font-size: 16px; }
            details { margin: 0.4em 0; }
            summary { cursor: pointer; }
            summary h1, summary h2, summary h3, summary h4, summary h5, summary h6 { display: inline; }
            </style>
            </head>
            <body>
            <main>
            {{body}}
            </main>
            </body>
            </html>
            """;
    }

    /// <summary>يصدّر الملاحظة الحالية إلى ملف HTML يختاره المستخدم (يفتحه Word مباشرة).</summary>
    void ExportNoteHtml()
    {
        if (currentNote == null) { Announce(L.T("لا توجد ملاحظة مفتوحة", "No note is open")); return; }
        SaveCurrent();
        var name = vault.DisplayName(currentNote);
        using var dlg = new SaveFileDialog
        {
            Title = L.T("تصدير الملاحظة إلى HTML", "Export note to HTML"),
            Filter = "HTML (*.html)|*.html",
            FileName = Vault.Sanitize(name) + ".html",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            File.WriteAllText(dlg.FileName, BuildNoteHtml(name, editor.Text), new UTF8Encoding(false));
            Announce(L.T($"صُدّرت الملاحظة إلى {Path.GetFileName(dlg.FileName)}",
                         $"Exported to {Path.GetFileName(dlg.FileName)}"));
        }
        catch (Exception ex) { Msg(L.T("تعذّر التصدير: ", "Could not export: ") + ex.Message); }
    }

    /// <summary>يصدّر كل ملاحظات القبو إلى مجلد HTML مع صفحة فهرس تربطها.</summary>
    void ExportVaultHtml()
    {
        SaveCurrent();
        using var dlg = new FolderBrowserDialog
        {
            Description = L.T("اختر مجلداً لتصدير القبو إليه", "Choose a folder to export the vault into"),
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        var target = Path.Combine(dlg.SelectedPath,
            Vault.Sanitize($"{Path.GetFileName(vault.Root)} HTML {DateTime.Now:yyyy-MM-dd HHmm}"));
        int count = 0;
        try
        {
            Directory.CreateDirectory(target);
            var index = new StringBuilder();
            foreach (var note in vault.AllNotes().OrderBy(p => vault.RelativeName(p), StringComparer.CurrentCultureIgnoreCase))
            {
                var noteName = vault.DisplayName(note);
                var fileName = Vault.Sanitize(vault.RelativeName(note).Replace(Path.DirectorySeparatorChar, '-')) + ".html";
                File.WriteAllText(Path.Combine(target, fileName),
                                  BuildNoteHtml(noteName, File.ReadAllText(note)), new UTF8Encoding(false));
                index.Append($"<li><a href=\"{WebUtility.HtmlEncode(Uri.EscapeDataString(fileName))}\">")
                     .Append(WebUtility.HtmlEncode(vault.RelativeName(note)))
                     .Append("</a></li>\n");
                count++;
            }
            var indexTitle = L.T($"فهرس {Path.GetFileName(vault.Root)}", $"Index of {Path.GetFileName(vault.Root)}");
            File.WriteAllText(Path.Combine(target, "index.html"),
                BuildNoteHtml(indexTitle, $"# {indexTitle}\n\n") .Replace("</main>", $"<ul>\n{index}</ul>\n</main>"),
                new UTF8Encoding(false));
        }
        catch (Exception ex) { Msg(L.T("تعذّر التصدير: ", "Could not export: ") + ex.Message); return; }

        var open = MessageBox.Show(this,
            L.T($"صُدّرت {count} ملاحظة إلى:\n{target}\n\nهل تفتح المجلد؟",
                $"Exported {count} notes to:\n{target}\n\nOpen the folder?"),
            L.T("تصدير القبو", "Export vault"), MessageBoxButtons.YesNo, MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button1, L.MsgOptions);
        if (open == DialogResult.Yes)
            try { Process.Start("explorer.exe", target); } catch { }
        else Announce(L.T($"صُدّرت {count} ملاحظة", $"Exported {count} notes"));
    }

    /// <summary>
    /// يلفّ كل عنوان ومحتواه داخل عنصر details قابل للطي (مفتوح افتراضياً)،
    /// وينهي كل قسم عند أول عنوان بنفس المستوى أو أعلى — كما في Apple Notes.
    /// </summary>
    static string MakeCollapsible(string body)
    {
        var rx = new Regex(@"<h([1-6])[^>]*>.*?</h\1>", RegexOptions.Singleline);
        var result = new StringBuilder();
        var stack = new Stack<int>();
        int pos = 0;
        foreach (Match m in rx.Matches(body))
        {
            result.Append(body, pos, m.Index - pos);
            int level = m.Value[2] - '0';
            while (stack.Count > 0 && stack.Peek() >= level)
            {
                result.Append("</details>");
                stack.Pop();
            }
            if (level == 1)
            {
                // العنوان الرئيسي لا يُطوى: محتواه يبقى ظاهراً دائماً
                result.Append(m.Value);
            }
            else
            {
                // الأقسام (مستوى 2) تبدأ مفتوحة، والتفاصيل العميقة (3 فأكثر) مطوية
                result.Append(level == 2 ? "<details open><summary>" : "<details><summary>")
                      .Append(m.Value).Append("</summary>");
                stack.Push(level);
            }
            pos = m.Index + m.Length;
        }
        result.Append(body, pos, body.Length - pos);
        while (stack.Count > 0)
        {
            result.Append("</details>");
            stack.Pop();
        }
        return result.ToString();
    }

    // ---------- الجداول ----------

    /// <summary>
    /// إنشاء جدول جديد أو تحرير الجدول الواقف عليه المؤشر عبر محرر شبكي يقرؤه NVDA،
    /// دون أن يكتب المستخدم أي رمز من رموز جداول Markdown بنفسه.
    /// </summary>
    void EditTable()
    {
        if (EditingLocked()) return;
        if (currentNote == null) { Announce(L.T("لا توجد ملاحظة مفتوحة", "No note is open")); return; }
        var text = editor.Text;
        var lines = editor.Lines;
        int caretLine = lines.Length == 0 ? 0 : Math.Min(LineFromIndex(text, editor.SelectionStart), lines.Length - 1);

        if (lines.Length > 0 && TryParseTable(lines, caretLine, out int start, out int end, out var headers, out var rows))
        {
            using var dlg = new TableEditorForm(headers, rows);
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var md = SerializeTable(dlg.ResultHeaders, dlg.ResultRows);
            int startIdx = LineStartIndex(text, start);
            int endIdx = end + 1 < lines.Length ? LineStartIndex(text, end + 1) : text.Length;
            editor.Select(startIdx, endIdx - startIdx);
            editor.SelectedText = md;
            editor.Select(startIdx, 0);
            FocusEditorFresh();
            Announce(L.T($"حُدّث الجدول: {dlg.ResultRows.Count} صف و{dlg.ResultHeaders.Length} عمود",
                         $"Table updated: {dlg.ResultRows.Count} rows and {dlg.ResultHeaders.Length} columns"));
        }
        else
        {
            using var size = new TableSizeForm();
            if (size.ShowDialog(this) != DialogResult.OK) return;
            var newHeaders = Enumerable.Range(1, size.ChosenColumns)
                .Select(i => L.T($"عمود {i}", $"Column {i}")).ToArray();
            var newRows = Enumerable.Range(0, size.ChosenRows)
                .Select(_ => new string[size.ChosenColumns]).ToList();
            using var dlg = new TableEditorForm(newHeaders, newRows);
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var md = SerializeTable(dlg.ResultHeaders, dlg.ResultRows);
            int caret = editor.SelectionStart;
            bool atLineStart = caret == 0 || (caret <= text.Length && caret > 0 && text[caret - 1] == '\n');
            editor.SelectedText = (atLineStart ? "" : "\r\n") + md;
            FocusEditorFresh();
            Announce(L.T($"أُدرج جدول: {dlg.ResultRows.Count} صف و{dlg.ResultHeaders.Length} عمود",
                         $"Table inserted: {dlg.ResultRows.Count} rows and {dlg.ResultHeaders.Length} columns"));
        }
    }

    static bool IsTableLine(string line) => line.TrimStart().StartsWith('|');

    /// <summary>هل هذا صف الفواصل في جدول Markdown مثل | --- | :--- |؟</summary>
    static bool IsSeparatorRow(string line)
    {
        if (!IsTableLine(line)) return false;
        var cells = SplitTableRow(line);
        return cells.Any(c => c.Contains('-')) &&
               cells.All(c => c.Length == 0 || Regex.IsMatch(c, @"^:?-+:?$"));
    }

    /// <summary>يفصل خلايا صف جدول Markdown مع مراعاة العمود المهرّب بشرطة مائلة.</summary>
    static string[] SplitTableRow(string line)
    {
        var t = line.Trim().Replace("\\|", "\u0001");
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|')) t = t[..^1];
        return t.Split('|').Select(c => c.Replace("\u0001", "|").Trim()).ToArray();
    }

    /// <summary>يتعرف على كتلة الجدول المحيطة بسطر المؤشر ويفكك رؤوسها وصفوفها.</summary>
    static bool TryParseTable(string[] lines, int caretLine, out int start, out int end,
        out string[] headers, out List<string[]> rows)
    {
        headers = Array.Empty<string>();
        rows = new List<string[]>();
        start = end = -1;
        if (!IsTableLine(lines[caretLine])) return false;

        start = caretLine;
        while (start > 0 && IsTableLine(lines[start - 1])) start--;
        end = caretLine;
        while (end + 1 < lines.Length && IsTableLine(lines[end + 1])) end++;

        var block = new List<string[]>();
        for (int i = start; i <= end; i++) block.Add(SplitTableRow(lines[i]));

        headers = block[0];
        // جدول برؤوس أقل من خلايا صفوفه: نكمل الرؤوس كي لا تضيع الخلايا الزائدة عند التحرير
        int width = block.Max(b => b.Length);
        if (headers.Length < width)
            headers = headers.Concat(Enumerable.Range(headers.Length + 1, width - headers.Length)
                .Select(i => L.T($"عمود {i}", $"Column {i}"))).ToArray();
        int dataStart = block.Count > 1 && IsSeparatorRow(lines[start + 1]) ? 2 : 1;
        for (int i = dataStart; i < block.Count; i++) rows.Add(block[i]);
        return true;
    }

    /// <summary>يكتب الجدول بصيغة Markdown الصحيحة: رؤوس، صف فاصل، ثم الصفوف.</summary>
    static string SerializeTable(string[] headers, List<string[]> rows)
    {
        static string Esc(string? s) =>
            (s ?? "").Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|").Trim();

        var sb = new StringBuilder();
        sb.Append("| ").Append(string.Join(" | ", headers.Select(Esc))).Append(" |\r\n");
        sb.Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", headers.Length))).Append("\r\n");
        foreach (var r in rows)
            sb.Append("| ")
              .Append(string.Join(" | ", headers.Select((_, i) => Esc(i < r.Length ? r[i] : ""))))
              .Append(" |\r\n");
        return sb.ToString();
    }

    // ---------- النسخ الاحتياطي والإعدادات ----------

    void BackupNow()
    {
        SaveCurrent();
        if (string.IsNullOrWhiteSpace(settings.BackupFolder))
        {
            Msg(L.T("حدد مجلد النسخ الاحتياطي أولاً من الإعدادات. اختر مجلداً داخل Google Drive أو OneDrive لرفع النسخ إلى السحابة تلقائياً.",
                    "Set the backup folder in Settings first. Choose a folder inside Google Drive or OneDrive to sync backups to the cloud automatically."));
            OpenSettings();
            if (string.IsNullOrWhiteSpace(settings.BackupFolder)) return;
        }
        // مجلد نسخ داخل القبو نفسه يجعل الضغط يحاول ضم الملف الذي يكتبه فيفشل،
        // وتتراكم النسخ القديمة داخل كل نسخة جديدة
        var backupFull = Path.GetFullPath(settings.BackupFolder!);
        var vaultFull = Path.GetFullPath(vault.Root);
        if (string.Equals(backupFull, vaultFull, StringComparison.OrdinalIgnoreCase) ||
            backupFull.StartsWith(vaultFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            Msg(L.T("مجلد النسخ الاحتياطي لا يصح أن يكون داخل مجلد القبو نفسه. اختر مجلداً خارجه من الإعدادات.",
                    "The backup folder cannot be inside the vault itself. Choose a folder outside it in Settings."));
            return;
        }
        try
        {
            var name = CreateBackupZip();
            Announce(L.T($"تم إنشاء النسخة الاحتياطية: {name}", $"Backup created: {name}"));
        }
        catch (Exception ex) { Msg(L.T("تعذر إنشاء النسخة الاحتياطية: ", "Could not create the backup: ") + ex.Message); }
    }

    /// <summary>
    /// ينشئ نسخة zip من القبو في مجلد النسخ ويحذف الأقدم مبقياً آخر N نسخ.
    /// يعيد اسم الملف المنشأ. يفترض أن مجلد النسخ مضبوط وصالح.
    /// </summary>
    string CreateBackupZip()
    {
        Directory.CreateDirectory(settings.BackupFolder!);
        var vaultName = Path.GetFileName(vault.Root);
        var name = $"Daftari-{vaultName}-{DateTime.Now:yyyy-MM-dd-HHmmss}.zip";
        var dest = Path.Combine(settings.BackupFolder!, name);
        if (File.Exists(dest)) File.Delete(dest);
        ZipFile.CreateFromDirectory(vault.Root, dest, CompressionLevel.Optimal, includeBaseDirectory: false);
        PruneOldBackups(vaultName);
        return name;
    }

    /// <summary>يبقي أحدث settings.BackupKeep نسخة لهذا القبو ويحذف ما قبلها كي لا يمتلئ القرص.</summary>
    void PruneOldBackups(string vaultName)
    {
        try
        {
            int keep = Math.Max(1, settings.BackupKeep);
            var old = new DirectoryInfo(settings.BackupFolder!)
                .GetFiles($"Daftari-{vaultName}-*.zip")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(keep);
            foreach (var f in old)
                try { f.Delete(); } catch { }
        }
        catch { }
    }

    /// <summary>
    /// نسخة احتياطية صامتة عند إغلاق التطبيق (إن كان مجلد النسخ مضبوطاً وصالحاً).
    /// لا تُظهر أي رسالة كي لا تعطّل الإغلاق؛ الأخطاء تُبتلع عمداً.
    /// </summary>
    void BackupOnExit()
    {
        if (!settings.AutoBackupOnExit || string.IsNullOrWhiteSpace(settings.BackupFolder)) return;
        try
        {
            var backupFull = Path.GetFullPath(settings.BackupFolder!);
            var vaultFull = Path.GetFullPath(vault.Root);
            if (string.Equals(backupFull, vaultFull, StringComparison.OrdinalIgnoreCase) ||
                backupFull.StartsWith(vaultFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return; // مجلد نسخ داخل القبو: نتجاهل بصمت بدل تعطيل الإغلاق
            CreateBackupZip();
        }
        catch { }
    }

    /// <summary>
    /// يستعيد نسخة احتياطية إلى مجلد جديد بجوار القبو الحالي — لا يكتب فوق ملاحظاتك أبداً —
    /// ثم يعرض فتح القبو المستعاد.
    /// </summary>
    void RestoreBackup()
    {
        if (string.IsNullOrWhiteSpace(settings.BackupFolder))
        {
            Msg(L.T("حدد مجلد النسخ الاحتياطي أولاً من الإعدادات.",
                    "Set the backup folder in Settings first."));
            return;
        }
        var backups = Vault.BackupsIn(settings.BackupFolder!).ToList();
        if (backups.Count == 0)
        {
            Msg(L.T("لا توجد نسخ احتياطية في المجلد المحدد.", "No backups found in the chosen folder."));
            return;
        }

        using var picker = new ListPickForm(L.T("استعادة نسخة احتياطية", "Restore a backup"),
                                            L.T("اختر النسخة (الأحدث أولاً)", "Choose a backup (newest first)"));
        foreach (var (path, when, size) in backups)
            picker.AddItem(L.T($"{Path.GetFileNameWithoutExtension(path)} — {when:yyyy-MM-dd HH:mm} — {size / 1024 / 1024} ميغابايت",
                               $"{Path.GetFileNameWithoutExtension(path)} — {when:yyyy-MM-dd HH:mm} — {size / 1024 / 1024} MB"),
                            path);
        if (picker.ShowDialog(this) != DialogResult.OK || picker.Result is not string zip) return;

        var parent = Path.GetDirectoryName(vault.Root)!;
        var name = L.T($"{Path.GetFileName(vault.Root)} مستعادة {DateTime.Now:yyyy-MM-dd HHmm}",
                       $"{Path.GetFileName(vault.Root)} restored {DateTime.Now:yyyy-MM-dd HHmm}");
        string restored;
        try
        {
            SaveCurrent();
            restored = Vault.RestoreBackupTo(zip, parent, name);
        }
        catch (Exception ex) { Msg(L.T("تعذّرت الاستعادة: ", "Could not restore: ") + ex.Message); return; }

        var open = MessageBox.Show(this,
            L.T($"استُعيدت النسخة في مجلد جديد بجوار قبوك الحالي:\n{restored}\n\nملاحظاتك الحالية لم تُمس.\nهل تفتح القبو المستعاد الآن؟",
                $"The backup was restored into a new folder next to your current vault:\n{restored}\n\nYour current notes were not touched.\nOpen the restored vault now?"),
            L.T("استعادة نسخة احتياطية", "Restore a backup"), MessageBoxButtons.YesNo, MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button1, L.MsgOptions);

        if (open == DialogResult.Yes) OpenVault(restored);
        else Announce(L.T($"استُعيدت النسخة في {Path.GetFileName(restored)}", $"Restored into {Path.GetFileName(restored)}"));
    }

    /// <summary>
    /// يغيّر كلمة مرور ملاحظة مقفلة: يفك التشفير بالحالية ثم يعيده بمفتاح جديد،
    /// ولا يكتب الملف إلا بعد التحقق من إمكانية فكّه بكلمة المرور الجديدة.
    /// </summary>
    void ChangeNotePassword()
    {
        string? path = tree.SelectedNode?.Tag as string ?? currentNote;
        if (path == null || !File.Exists(path) || !NoteCrypto.IsEncrypted(path))
        {
            Announce(L.T("اختر ملاحظة مقفلة أولاً", "Select a locked note first"));
            return;
        }
        if (string.Equals(path, currentNote, StringComparison.OrdinalIgnoreCase)) SaveCurrent();
        if (!TryReadNote(path, out string text)) return;      // يطلب كلمة المرور الحالية إن لزم

        using var dlg = new PasswordSetForm(vault.DisplayName(path));
        dlg.Text = L.T($"كلمة مرور جديدة: {vault.DisplayName(path)}", $"New password: {vault.DisplayName(path)}");
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var key = NoteCrypto.CreateKey(dlg.Password);
            var blob = NoteCrypto.Encrypt(text, key);
            // تحقق قاطع قبل الكتابة: لو أخفق شيء يبقى الملف القديم سليماً بكلمته القديمة
            if (NoteCrypto.Decrypt(blob, NoteCrypto.DeriveKeyFor(blob, dlg.Password)) != text)
                throw new CryptographicException("فشل التحقق");

            Vault.WriteNoteAtomically(path, blob);
            if (sessionKeys.Remove(path, out var old)) old.Wipe();
            sessionKeys[path] = key;
            if (string.Equals(path, currentNote, StringComparison.OrdinalIgnoreCase))
                currentNoteStamp = StampOf(path);
            Announce(L.T("تغيّرت كلمة مرور الملاحظة", "The note's password was changed"));
        }
        catch (Exception ex)
        {
            Msg(L.T("تعذّر تغيير كلمة المرور ولم تتغيّر ملاحظتك: ",
                    "Could not change the password and your note is unchanged: ") + ex.Message);
        }
    }

    void OpenSettings()
    {
        using var dlg = new SettingsForm(settings);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (dlg.LanguageChanged)
        {
            var answer = MessageBox.Show(this,
                L.T("تغيّرت لغة التطبيق. هل تريد إعادة التشغيل الآن لتطبيقها؟",
                    "The application language changed. Restart now to apply it?"),
                L.T("إعادة التشغيل", "Restart"), MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1, L.MsgOptions);
            if (answer == DialogResult.Yes)
            {
                SaveCurrent();
                settings.Save();
                Application.Restart();
                return;
            }
        }
        Announce(L.T("حُفظت الإعدادات", "Settings saved"));
    }

    // ---------- العرض والإعلانات ----------

    /// <summary>يطبّق أبعاد الفاصل وحالة إخفاء الشجرة المحفوظة، بعد أن يصير للفاصل عرضه النهائي.</summary>
    void ApplySavedLayout()
    {
        split.Panel1MinSize = 120;
        split.Panel2MinSize = 240;
        int max = split.Width - split.Panel2MinSize - split.SplitterWidth;
        if (max > split.Panel1MinSize)
            split.SplitterDistance = Math.Clamp(settings.SplitterDistance, split.Panel1MinSize, max);
        split.Panel1Collapsed = settings.TreeHidden;
    }

    /// <summary>ينقل التركيز إلى الشجرة، ويظهرها أولاً إن كانت مخفية.</summary>
    void FocusTree()
    {
        if (split.Panel1Collapsed) ToggleTree();
        tree.Focus();
    }

    /// <summary>يُظهر أو يُخفي شجرة الملاحظات فيمنح المحرر كامل النافذة؛ الحالة محفوظة بين الجلسات.</summary>
    void ToggleTree()
    {
        bool hide = !split.Panel1Collapsed;
        if (hide && tree.Focused) editor.Focus(); // لا نترك التركيز في لوحة ستُخفى
        split.Panel1Collapsed = hide;
        settings.TreeHidden = hide;
        settings.Save();
        Announce(hide
            ? L.T("أُخفيت شجرة الملاحظات، المحرر يملأ النافذة", "Notes tree hidden, the editor fills the window")
            : L.T("ظهرت شجرة الملاحظات", "Notes tree shown"));
    }

    void ToggleDirection()
    {
        bool rtl = editor.RightToLeft != RightToLeft.Yes;
        editor.RightToLeft = rtl ? RightToLeft.Yes : RightToLeft.No;
        settings.EditorRightToLeft = rtl;
        settings.Save();
        Announce(rtl
            ? L.T("اتجاه النص: من اليمين إلى اليسار", "Text direction: right to left")
            : L.T("اتجاه النص: من اليسار إلى اليمين", "Text direction: left to right"));
    }

    /// <summary>
    /// مع الالتفاف يُقسم السطر الطويل بصرياً على عرض النافذة فيقرؤه NVDA قطعاً قصيرة؛
    /// تعطيله يجعل كل سطر منطقي يُقرأ كاملاً مهما طال.
    /// </summary>
    void ToggleWrap()
    {
        int caret = editor.SelectionStart; // تغيير الالتفاف يعيد إنشاء الحقل داخلياً
        settings.WordWrap = !settings.WordWrap;
        editor.WordWrap = settings.WordWrap;
        editor.ScrollBars = settings.WordWrap ? ScrollBars.Vertical : ScrollBars.Both;
        editor.Select(Math.Min(caret, editor.TextLength), 0);
        settings.Save();
        Announce(settings.WordWrap
            ? L.T("التفاف الأسطر مفعّل: السطر الطويل يُقسم على عرض النافذة", "Word wrap on: long lines split at the window width")
            : L.T("التفاف الأسطر معطّل: كل سطر يُقرأ كاملاً مهما طال", "Word wrap off: every line is read in full"));
    }

    void ChangeFont(int delta)
    {
        var old = editor.Font;
        var size = Math.Clamp(old.Size + delta, 8f, 40f);
        editor.Font = new Font(old.FontFamily, size);
        old.Dispose();
        settings.FontSize = size;
        settings.Save();
        Announce(L.T($"حجم الخط {size}", $"Font size {size}"));
    }

    void UpdateCount()
    {
        var text = editor.Text;
        int words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        countLabel.Text = L.T($"الكلمات: {words} | الأحرف: {text.Length}", $"Words: {words} | Characters: {text.Length}");
    }

    /// <summary>
    /// إعلان نصي يقرؤه NVDA عبر إشعارات UI Automation، مع عرضه في شريط الحالة.
    /// interrupt=false يجعل الإعلان ينتظر انتهاء كلام NVDA الجاري (مثل إعلان انتقال التركيز) بدل مقاطعته.
    /// </summary>
    void Announce(string message, bool interrupt = true)
    {
        statusLabel.Text = message;
        // الإشعار يصدر من العنصر الذي عليه التركيز ليضمن NVDA التقاطه وقراءته
        Control source = this;
        Control? c = ActiveControl;
        while (c != null) { source = c; c = (c as ContainerControl)?.ActiveControl; }
        try
        {
            source.AccessibilityObject.RaiseAutomationNotification(
                AutomationNotificationKind.ActionCompleted,
                interrupt ? AutomationNotificationProcessing.MostRecent : AutomationNotificationProcessing.All,
                message);
        }
        catch { }
    }

    void Msg(string message) =>
        MessageBox.Show(this, message, L.T("دفتري", "Daftari"), MessageBoxButtons.OK, MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button1, L.MsgOptions);

    // ---------- نصوص ----------

    static string HelpText => L.En ? HelpTextEn : HelpTextAr;
    static string WelcomeText => L.En ? WelcomeTextEn : WelcomeTextAr;

    static string SampleTemplate => L.En ? SampleTemplateEn : SampleTemplateAr;

    const string SampleTemplateAr =
"""
# {{العنوان}}

التاريخ: {{التاريخ}}

## الفكرة الرئيسية

{{المؤشر}}

## التفاصيل

## الخطوات التالية

- [ ]

<!--
متغيّرات القالب المتاحة:
{{العنوان}} اسم الملاحظة الجديدة
{{التاريخ}} التاريخ والوقت بالتنسيق المختار في الإعدادات
{{الوقت}} الساعة والدقيقة
{{التاريخ_رقمي}} التاريخ بصيغة سنة-شهر-يوم
{{المؤشر}} موضع مؤشر الكتابة بعد إنشاء الملاحظة
سمِّ قالباً باسم «يومية» ليُستعمل تلقائياً مع ملاحظة اليوم.
-->
""";

    const string SampleTemplateEn =
"""
# {{title}}

Date: {{date}}

## Main idea

{{cursor}}

## Details

## Next steps

- [ ]

<!--
Available template variables:
{{title}} the new note's name
{{date}} date and time in the format chosen in Settings
{{time}} hours and minutes
{{isodate}} date as year-month-day
{{cursor}} where the caret lands after the note is created
Name a template "Daily" to have it used automatically for today's note.
-->
""";

    const string HelpTextAr =
"""
اختصارات دفتري

الملفات:
Ctrl+N — ملاحظة جديدة
F7 — ملاحظة من قالب (قوالبك ملاحظات في مجلد «قوالب»،
وتدعم متغيّرات مثل {{العنوان}} و{{التاريخ}} و{{المؤشر}}،
وقالب باسم «يومية» يُستعمل تلقائياً مع ملاحظة اليوم Ctrl+D)
Ctrl+Shift+N — مجلد جديد
F2 — إعادة تسمية العنصر المحدد
Ctrl+Shift+M — نقل الملاحظة أو المجلد إلى مجلد آخر (شجرة مجلدات)
تغيير السطر الأول (# عنوان) يعيد تسمية الملف تلقائياً عند الحفظ
أو مغادرة المحرر، ويحدّث الروابط (يُعطَّل من الإعدادات)
Delete (في الشجرة) — نقل إلى المحذوفات
Ctrl+S — حفظ (الحفظ يتم تلقائياً أيضاً)
F5 — تحديث شجرة الملاحظات
Ctrl+O — فتح قبو آخر
Ctrl+Shift+B — نسخة احتياطية الآن
(وهناك نسخة تلقائية عند إغلاق التطبيق، تُضبط من الإعدادات
مع عدد النسخ المحفوظة ويُحذف الأقدم تلقائياً)
Ctrl+, — الإعدادات (اللغة، تنسيق التاريخ، مجلد النسخ الاحتياطي)

قفل الملاحظات الحساسة (قائمة ملف أو قائمة السياق):
التنقل بالأسهم في الشجرة لا يفتح الملاحظة المقفلة ولا يطلب كلمة المرور،
فاضغط Enter عليها لفتحها. وبعد فتحها مرة تبقى مفتوحة حتى إقفال الجلسة.
"قفل الملاحظة بكلمة مرور" يشفّرها بمعيار AES-256-GCM ويحذف الأصل الواضح،
و"إزالة القفل" تعيدها ملاحظة عادية، وF8 يُقفل كل ما فتحته في الجلسة.
تنبيهات: نسيان كلمة المرور يعني ضياع الملاحظة بلا استرجاع، واسم الملف يبقى
ظاهراً، والملاحظات المقفلة خارج البحث والمعاينة ما لم تفتحها.
مفتاح قائمة السياق (أو Shift+F10) على أي عنصر في الشجرة —
قائمة إجراءات تتكيّف: فتح كـ HTML، تسمية، نقل، مشاركة مجلد كـ zip، حذف
قائمة ملف > المحذوفات... — استرجاع المحذوف أو حذفه نهائياً أو إفراغ السلة

الترتيب (قائمة عرض > ترتيب الملاحظات):
اختر المعيار (الاسم/تاريخ التعديل/تاريخ الإنشاء)،
والاتجاه (تصاعدي/تنازلي)، والتجميع (المجلدات أولاً/الملاحظات أولاً/مختلط)

التنقل:
Ctrl+P — فتح ملاحظة بسرعة بالاسم
Ctrl+Tab — العودة إلى الملاحظة السابقة (ذهاب وإياب)
Ctrl+R — الملاحظات الأخيرة
Ctrl+I — أين أنا؟ (اسم الملاحظة والقسم والسطر وعدد الكلمات)
Ctrl+E — الانتقال إلى المحرر
Ctrl+Shift+E — الانتقال إلى شجرة الملاحظات
Ctrl+Shift+S — إظهار أو إخفاء شجرة الملاحظات (يمنح المحرر كامل النافذة)
F6 — التبديل بين الشجرة والمحرر
Ctrl+سهم لأعلى أو لأسفل — التنقل بين الفقرات (مع التفاف الأسطر)
أو بين العناوين (مع تعطيل التفاف الأسطر بـ Ctrl+Shift+W)
Alt+سهم لأعلى أو لأسفل — القفز بين العناوين دائماً
Ctrl+J — قائمة عناوين الملاحظة الحالية
Ctrl+D — ملاحظة اليوم (تُنشأ في مجلد اليوميات)

الروابط:
اكتب [[ فتُفتح قائمة الملاحظات لإكمال الرابط تلقائياً (تُعطَّل من الإعدادات).
Ctrl+Enter — اتباع الرابط عند مؤشر الكتابة
Ctrl+K — إدراج رابط عبر البحث عن ملاحظة
Ctrl+B — الروابط الواردة إلى الملاحظة الحالية، ومعها قسم
"إشارات غير مرتبطة" لملاحظات تذكر اسمها كنص عادٍ،
واضغط F2 على أي إشارة لتحويلها إلى رابط
Ctrl+L — الروابط الصادرة من الملاحظة الحالية (فتح مباشر)

البحث:
Ctrl+F — بحث داخل الملاحظة، ثم F3 للتالي
Ctrl+H — بحث واستبدال داخل الملاحظة (استبدال التالي أو الكل)
Ctrl+Shift+F — البحث في كل ملاحظات القبو
(يقبل عدة كلمات: تُعرض الملاحظات التي تحوي كل الكلمات ولو في أسطر متفرقة)
Ctrl+T — استعراض الوسوم (اكتب #وسم في أي ملاحظة)

المهام:
F4 — يحوّل السطر إلى مهمة، أو يبدّل بين مفتوحة ومنجزة (أو Ctrl+Shift+X)
Ctrl+M — كل مهام القبو في قائمة واحدة (أو Ctrl+Shift+O): Enter يفتح مصدر المهمة،
ومسافة أو F2 تعلّمها منجزة من مكانها دون مغادرة القائمة

التحرير:
Ctrl+Z — تراجع
Ctrl+Y أو Ctrl+Shift+Z — إعادة
Ctrl+Shift+سهم لأعلى أو لأسفل — تحديد حتى حدود الفقرة
Ctrl+Shift+G — جدول: إنشاء جدول جديد، أو تحرير الجدول الواقف عليه المؤشر
(تحرر الخلايا في شبكة يقرؤها NVDA صفاً وعموداً كما في Excel،
والتطبيق يكتب رموز Markdown بنفسه — لا حاجة لكتابة أي عود |،
ولقراءة الجداول بأريح طريقة افتحها بـ Ctrl+Shift+H في المتصفح
وتنقل بين الخلايا بأوامر الجداول Ctrl+Alt+الأسهم)
Ctrl+Shift+K — إدراج كتلة كود برمجي (يكتب الأسوار ``` بنفسه،
وإن كان هناك نص محدد يلفّه داخل الكتلة مباشرة)
Ctrl+Shift+T — إدراج التاريخ والوقت الحاليين
Ctrl+Shift+C — نسخ الملاحظة كاملة إلى الحافظة
Ctrl+Shift+U — نسخ مسار الملف أو المجلد المحدد إلى الحافظة
Ctrl+Shift+H — فتح الملاحظة بصيغة HTML في المتصفح
(في المتصفح يقرأ NVDA العناوين والقوائم دلالياً بدون رموز،
وكل قسم قابل للطي والتوسيع بضغط Enter على عنوانه؛
العنوان الرئيسي لا يُطوى، والأقسام مستوى 2 تبدأ مفتوحة،
والتفاصيل العميقة مستوى 3 فأكثر تبدأ مطوية داخل أقسامها،
وتتنقل بين العناوين بحرف H كأي صفحة ويب)

العرض:
Ctrl+Shift+D — تبديل اتجاه النص في المحرر
Ctrl+Shift+W — تبديل التفاف الأسطر
F9 — وضع القراءة: يقفل التحرير ويبقي التحديد والنسخ، ومرّةً أخرى للعودة إلى التحرير
(مع الالتفاف يقرأ NVDA السطر الطويل قطعاً بعرض النافذة،
وبدونه يقرأ كل سطر كاملاً مهما طال)
Ctrl+= و Ctrl+- — تكبير وتصغير الخط

ملاحظة: الملاحظات ملفات Markdown عادية في مجلد القبو،
ويمكن فتح نفس المجلد ببرنامج Obsidian أو أي محرر آخر.
""";

    const string HelpTextEn =
"""
Daftari shortcuts

Files:
Ctrl+N — new note
F7 — new note from a template (templates are notes in the
"قوالب" folder and support variables such as {{title}}, {{date}} and
{{cursor}}; a template named "Daily" is used automatically for Ctrl+D)
Ctrl+Shift+N — new folder
F2 — rename selected item
Ctrl+Shift+M — move the note or folder to another folder (folder tree)
Editing the first line (# title) renames the file automatically on save
or when leaving the editor, and updates links (can be disabled in Settings)
Delete (in the tree) — move to trash
Ctrl+S — save (autosave also runs)
F5 — refresh the notes tree
Ctrl+O — open another vault
Ctrl+Shift+B — back up now
(an automatic backup also runs when the app closes; configure it and
how many backups to keep in Settings — the oldest are deleted)
Ctrl+, — settings (language, date format, backup folder)

Locking sensitive notes (File menu or the context menu):
Arrowing through the tree never opens a locked note or asks for its password;
press Enter on it to open it. Once opened it stays open until the session locks.
"Lock note with a password" encrypts it with AES-256-GCM and deletes the
plain original; "Remove the note's lock" restores a normal note; F8 locks everything unlocked this session.
Notes: forgetting the password means the note is unrecoverable, the file name
stays visible, and locked notes stay out of search and preview until opened.
Applications key (or Shift+F10) on any tree item —
an actions menu that adapts: open as HTML, rename, move, share folder as zip, delete
File menu > Trash... — restore, permanently delete, or empty the trash

Sorting (View menu > Sort notes):
choose the key (name/modified/created),
direction (ascending/descending), and grouping (folders first/notes first/mixed)

Navigation:
Ctrl+P — quick open a note by name
Ctrl+Tab — switch back to the previous note
Ctrl+R — recent notes
Ctrl+I — where am I? (note, section, line, word count)
Ctrl+E — go to the editor
Ctrl+Shift+E — go to the notes tree
Ctrl+Shift+S — show or hide the notes tree (gives the editor the full window)
F6 — switch between tree and editor
Ctrl+Up or Down arrow — move between paragraphs (with word wrap on)
or between headings (with word wrap off via Ctrl+Shift+W)
Alt+Up or Down arrow — always jump between headings
Ctrl+J — list of headings in the current note
Ctrl+D — today's note (created in the journal folder)

Links:
Type [[ and the note list opens to complete the link (can be disabled in Settings).
Ctrl+Enter — follow the link at the caret
Ctrl+K — insert a link by searching for a note
Ctrl+B — backlinks to the current note, plus an "unlinked mentions"
section for notes that mention its name as plain text;
press F2 on a mention to convert it into a link
Ctrl+L — outgoing links from the current note (opens directly)

Search:
Ctrl+F — find in note, then F3 for next
Ctrl+H — find and replace in the note (replace next or all)
Ctrl+Shift+F — search all notes in the vault
(accepts several words: notes containing all of them, even on different lines)
Ctrl+T — browse tags (write #tag in any note)

Tasks:
F4 — turn the line into a task, or toggle open/done (or Ctrl+Shift+X)
Ctrl+M — every task in the vault in one list (or Ctrl+Shift+O): Enter opens its source,
Space or F2 marks it done without leaving the list

Editing:
Ctrl+Z — undo
Ctrl+Y or Ctrl+Shift+Z — redo
Ctrl+Shift+Up or Down arrow — select to paragraph boundary
Ctrl+Shift+G — table: create a new table, or edit the one at the caret
(you edit cells in a grid NVDA reads row by column like Excel,
and the app writes the Markdown syntax itself — no pipes needed;
to read tables comfortably open them with Ctrl+Shift+H in the browser
and move between cells with the table commands Ctrl+Alt+arrows)
Ctrl+Shift+K — insert a code block (writes the ``` fences itself,
and wraps the selection if text is selected)
Ctrl+Shift+T — insert current date and time
Ctrl+Shift+C — copy the entire note
Ctrl+Shift+U — copy the selected file or folder path
Ctrl+Shift+H — open the note as HTML in the browser
(NVDA reads headings and lists semantically there,
each section collapses and expands with Enter on its heading;
the main title never collapses, level-2 sections start open,
and deep sections of level 3+ start collapsed inside their parents,
and you can jump between headings with the H key)

View:
Ctrl+Shift+D — toggle editor text direction
Ctrl+Shift+W — toggle word wrap
F9 — reading mode: locks editing, keeps selecting and copying; press again to edit
(with wrap on NVDA reads long lines in window-width chunks,
with wrap off every line is read in full)
Ctrl+= and Ctrl+- — increase and decrease font size

Note: notes are plain Markdown files in the vault folder,
and the same folder can be opened with Obsidian or any editor.
""";

    const string WelcomeTextAr =
"""
# أهلاً بك في دفتري

دفتري تطبيق ملاحظات عربي صُمم ليعمل بسلاسة مع قارئ الشاشة NVDA.

كل ملاحظة هي ملف Markdown عادي داخل مجلد القبو، لذا ملاحظاتك ملكك دائماً ويمكن فتحها بأي برنامج آخر.

## أساسيات سريعة

- اضغط Ctrl+N لإنشاء ملاحظة جديدة.
- اضغط Ctrl+P لفتح أي ملاحظة بالاسم بسرعة.
- اضغط F6 للتنقل بين شجرة الملاحظات والمحرر.
- الحفظ تلقائي، وCtrl+S متاح دائماً.

## الروابط بين الملاحظات

اكتب اسم ملاحظة بين قوسين مربعين مزدوجين لإنشاء رابط، مثل: [[أفكار المشروع]]
ثم ضع المؤشر داخل الرابط واضغط Ctrl+Enter لفتحها (وستُنشأ إن لم تكن موجودة).
اضغط Ctrl+B في أي ملاحظة لمعرفة الملاحظات التي تشير إليها.

## الوسوم

اكتب #وسم في أي مكان، مثل: #مهم أو #عمل
ثم اضغط Ctrl+T لاستعراض كل الوسوم والملاحظات الحاوية لها.

اضغط F1 في أي وقت لعرض قائمة الاختصارات كاملة.

#ترحيب
""";

    const string WelcomeTextEn =
"""
# Welcome to Daftari

Daftari is a note-taking app designed to work smoothly with the NVDA screen reader.

Every note is a plain Markdown file inside the vault folder, so your notes are always yours and can be opened with any other program.

## Quick basics

- Press Ctrl+N to create a new note.
- Press Ctrl+P to quickly open any note by name.
- Press F6 to switch between the notes tree and the editor.
- Saving is automatic, and Ctrl+S is always available.

## Links between notes

Write a note name between double square brackets to create a link, like: [[Project ideas]]
Then place the caret inside the link and press Ctrl+Enter to open it (it is created if missing).
Press Ctrl+B in any note to see which notes point to it.

## Tags

Write #tag anywhere, like: #important or #work
Then press Ctrl+T to browse all tags and the notes containing them.

Press F1 at any time to show the full shortcut list.

#welcome
""";
}



