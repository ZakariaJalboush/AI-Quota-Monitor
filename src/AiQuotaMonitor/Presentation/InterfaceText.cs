using System.Windows;

namespace AiQuotaMonitor.Presentation;

internal static class InterfaceText
{
    // Resource references are live, so changing language never recreates the session.
    public static void Apply(ResourceDictionary resources, bool arabic)
    {
        void Label(string key, string en, string ar) => resources["Ui" + key] = arabic ? ar : en;
        Label("Dashboard", "Dashboard", "لوحة المراقبة");
        Label("Accounts", "Accounts", "الحسابات");
        Label("Settings", "Settings", "الإعدادات");
        Label("About", "About", "حول البرنامج");
        Label("Heading", "Quota Overview", "نظرة عامة على الحصص");
        Label("Subtitle", "Gemini and shared Claude + GPT quotas across your Google Antigravity accounts", "حصص Gemini والحصة المشتركة لـ Claude وGPT ضمن حسابات Google Antigravity");
        Label("Refresh", "Refresh", "تحديث");
        Label("Auto", "Auto-Refresh", "التحديث التلقائي");
        Label("Monitored", "Accounts", "الحسابات");
        Label("Active", "Active", "نشطة");
        Label("Lowest", "Lowest Quota", "أقل حصة");
        Label("Full", "Full Accounts", "حسابات ممتلئة");
        Label("Empty", "No accounts yet. Select Add Label to get started.", "لا توجد حسابات بعد. اختر إضافة اسم للبدء.");
        Label("CompactEmpty", "No accounts yet", "لا توجد حسابات بعد");
        Label("AccountsCount", "Accounts:", "الحسابات:");
        Label("Details", "Quota Details", "تفاصيل الحصص");
        Label("Connection", "Offline", "غير متصل");
        Label("Last", "Last updated", "آخر تحديث");
        Label("Add", "Add Label", "إضافة اسم");
        Label("Cleanup", "Clean Up", "تنظيف");
        Label("CleanupHint", "Delete leftover profile folders that belong to no account.",
            "احذف مجلدات الملفات المتبقية التي لا تنتمي لأي حساب.");
        Label("RefreshHint", "Read every account now instead of waiting for the interval.", "اقرأ كل الحسابات الآن بدل انتظار الفترة.");
        Label("Reveal", "Show or hide the address", "إظهار أو إخفاء العنوان");
        Label("Link", "Link Google", "ربط Google");
        Label("Remove", "Remove", "إزالة");
        Label("Name", "Account Label", "اسم الحساب");
        Label("Hint", "Add a local label, then select Link Google to connect each isolated account.", "أضف اسماً محلياً، ثم اختر ربط Google لربط كل حساب بشكل معزول.");
        Label("Language", "Language", "اللغة");
        Label("Save", "Save", "حفظ");
        Label("Cancel", "Cancel", "إلغاء");
        Label("Custom", "Custom…", "مخصص…");
        Label("CustomIntervalTitle", "Custom Refresh Interval", "فترة تحديث مخصصة");
        Label("CustomIntervalHint", "Enter a whole number from 1 to 1440 minutes.", "أدخل عدد دقائق صحيحاً من 1 إلى 1440 دقيقة.");
        Label("Minutes", "Interval in minutes", "الفترة بالدقائق");
        Label("CloseToTray", "Close to System Tray", "الإخفاء بجانب الساعة عند الإغلاق");
        Label("TrayHint", "X hides the window. Check the hidden icons menu or reopen the app to restore it. Ctrl+Q exits.", "زر × يخفي النافذة. لاستعادتها افتح قائمة الأيقونات المخفية أو شغّل البرنامج مجدداً. للخروج اضغط Ctrl+Q.");
        Label("StartWithWindows", "Start with Windows", "التشغيل التلقائي مع ويندوز");
        Label("StartWithWindowsHint", "Launch automatically when you sign in to Windows.", "تشغيل البرنامج تلقائيًا عند تسجيل الدخول إلى ويندوز.");
        Label("CliTitle", "Antigravity CLI", "أداة Antigravity CLI");
        Label("CliHint", "Required official Google CLI used to read quotas.", "أداة Google الرسمية المطلوبة لقراءة الحصص.");
        Label("CliDownload", "Download Page", "صفحة التنزيل");
        Label("CliCopy", "Copy Command", "نسخ الأمر");
        Label("CliCheck", "Check Again", "فحص مجددًا");
        Label("CliMissingTitle", "Antigravity CLI Required", "مطلوب تثبيت Antigravity CLI");
        Label("CliMissingExplain", "AI QUOTA MONITOR reads quotas through Google's official Antigravity CLI. Copy the PowerShell command below or open the official download page, then select Check Again.", "يقرأ AI QUOTA MONITOR الحصص عبر أداة Antigravity CLI الرسمية من Google. انسخ أمر PowerShell أدناه أو افتح صفحة التنزيل الرسمية، ثم اضغط فحص مجددًا.");
        Label("CliCommandCaption", "Official Windows PowerShell command:", "أمر التثبيت الرسمي في PowerShell:");
        Label("PinHint", "Keep this window above other windows", "تثبيت النافذة فوق النوافذ الأخرى");
        Label("UnpinHint", "Turn off always on top", "إلغاء التثبيت فوق النوافذ الأخرى");
        Label("Pin", "Always on Top", "دائمًا في المقدمة");
        Label("Min", "Minimize", "تصغير");
        Label("Max", "Maximize / restore", "تكبير أو استعادة");
        Label("Close", "Close", "إغلاق");
        Label("Unsaved", "Temporary changes only. Settings could not be read or saved.", "التغييرات مؤقتة. تعذّرت قراءة الإعدادات أو حفظها.");
        Label("TrayDenied", "Windows denied the tray icon. The window will minimize to the taskbar.", "رفض ويندوز إضافة الأيقونة بجانب الساعة. ستُصغّر النافذة إلى شريط المهام.");
        Label("Fallback", "Tray recovery unavailable. Minimized windows stay on the taskbar.", "الاستعادة من شريط النظام غير متاحة. ستبقى النافذة المصغّرة على شريط المهام.");
        Label("Diagnostics", "Recent Diagnostics", "التشخيصات الأخيرة");
        Label("Quit", "Exit (Ctrl+Q)", "إنهاء (Ctrl+Q)");
        Label("LoadFailed", "Could not load accounts. See About → Recent Diagnostics.", "تعذّر تحميل الحسابات. راجع التشخيصات الأخيرة في حول البرنامج.");
        Label("Stopping", "Stopping background work…", "جارٍ إيقاف المهام الخلفية…");
        Label("ExitTimeout", "Shutdown incomplete. Work is still stopping. Retry Exit.", "لم يكتمل الإغلاق. ما زال إيقاف المهام جارياً. أعد محاولة الخروج.");
        Label("RetryExit", "Retry Exit", "إعادة محاولة الخروج");
        Label("Exit", "Exit", "إنهاء");
        Label("Tray", "Hide to tray", "إخفاء في شريط النظام");
        Label("Floating", "Floating", "نافذة عائمة");
        Label("Mini", "Mini", "مصغّر");
        Label("Back", "Back to dashboard", "العودة للوحة المراقبة");
        Label("Explain", "Account labels are stored locally. Each Google account is linked in its own isolated profile without touching your IDE or browser sessions.", "تُحفظ أسماء الحسابات محلياً، ويُربط كل حساب Google داخل ملف معزول خاص به دون المساس بجلسات المتصفح أو الـ IDE.");
        Label("Shared", "Claude + GPT share the same Google quota", "يشترك Claude وGPT في حصة واحدة ضمن Google");
        Label("Waiting", "Waiting for first reading", "بانتظار أول قراءة");
        Label("More", "Account details", "تفاصيل الحساب");
        Label("Window", "Display Mode", "وضع العرض");
        Label("Weekly", "Weekly", "أسبوعي");
        resources["TextDirection"] = arabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
    }
}

