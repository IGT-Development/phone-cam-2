// PhoneCam 2 — единый установщик и деинсталлятор.
//
// Сборка (старый csc.exe, синтаксис C#5, файл в UTF-8 с BOM):
//   1) деинсталлятор (без ресурсов):
//      csc /nologo /target:winexe /out:build\Uninstall.exe /r:System.dll /r:System.Windows.Forms.dll PhoneCamInstaller.cs
//   2) установщик (со всем встроенным payload):
//      csc /nologo /target:winexe /out:PhoneCamSetup.exe /win32icon:phonecam.ico
//          /resource:build\Uninstall.exe,Uninstall.exe
//          /resource:server.exe,server.exe
//          /resource:phone.html,phone.html
//          /resource:preview.html,preview.html
//          /resource:phonecam.ico,phonecam.ico
//          /resource:README.md,README.md
//          /resource:dll\obs-virtualcam-module64.dll,obs64.dll
//          /resource:dll\obs-virtualcam-module32.dll,obs32.dll
//          PhoneCamInstaller.cs
//
// Режимы:
//   PhoneCamSetup.exe                 — установка в %LOCALAPPDATA%\PhoneCam2
//   PhoneCamSetup.exe /target:папка   — установка в другую папку (для проверок)
//   Uninstall.exe /uninstall          — полное удаление: файлы, DLL, реестр, ярлыки, автозапуск
//   /silent                           — без диалогов (для проверок)
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

static class PhoneCamInstaller
{
    const string Clsid = "{A3FCE0F5-3493-419F-958A-ABA1250EC20B}";
    const string CategoryVideoIn = "{860BB310-5D01-11D0-BD3B-00A0C911CE86}";
    const string CamName = "Phone Cam 2";
    const string RuleName = "PhoneCam";
    const string RunValueName = "PhoneCam2";

    static string TargetDir()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhoneCam2");
    }

    [STAThread]
    static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        string target = TargetDir();
        bool silent = false;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            if (a == "/silent") silent = true;
            else if (a.StartsWith("/target:")) target = args[i].Substring(8).TrimEnd('\\');
        }
        bool uninstall = args.Length > 0 && args[0].ToLowerInvariant() == "/uninstall";

        try
        {
            bool ok = uninstall ? Uninstall(target, silent) : Install(target, silent);
            return ok ? 0 : 1;
        }
        catch (Exception e)
        {
            if (!silent)
                MessageBox.Show("Ошибка Phone Cam 2 Setup: " + e.Message,
                    "Phone Cam 2", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    // ---------- установка ----------

    static bool Install(string target, bool silent)
    {
        KillRunningUnder(target);
        Directory.CreateDirectory(target);

        WriteResource(Path.Combine(target, "Phone Cam 2.exe"), "PhoneCam.exe");
        WriteResource(Path.Combine(target, "Phone Cam 2 server.exe"), "server.exe");
        WriteResource(Path.Combine(target, "phone.html"), "phone.html");
        WriteResource(Path.Combine(target, "preview.html"), "preview.html");
        WriteResource(Path.Combine(target, "phonecam.ico"), "phonecam.ico");
        WriteResource(Path.Combine(target, "README.md"), "README.md");
        WriteResource(Path.Combine(target, "Uninstall.exe"), "Uninstall.exe");

        Directory.CreateDirectory(Path.Combine(target, "dll"));
        WriteResource(Path.Combine(target, "dll", "obs-virtualcam-module64.dll"), "obs64.dll");
        WriteResource(Path.Combine(target, "dll", "obs-virtualcam-module32.dll"), "obs32.dll");

        RegisterCamera(target);
        TryFirewall("add");

        // ярлыки только для «настоящей» установки, иначе тесты засорят рабочий стол
        if (string.Equals(target, TargetDir(), StringComparison.OrdinalIgnoreCase))
        {
            MakeShortcut(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Phone Cam 2.lnk"),
                Path.Combine(target, "Phone Cam 2.exe"), target,
                Path.Combine(target, "phonecam.ico"));
            MakeShortcut(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Phone Cam 2.lnk"),
                Path.Combine(target, "Phone Cam 2.exe"), target,
                Path.Combine(target, "phonecam.ico"));
        }

        if (!silent)
        {
            DialogResult r = MessageBox.Show(
                "Phone Cam 2 установлен в:\n" + target +
                "\n\nЗапустить Phone Cam 2 сейчас?",
                "Phone Cam 2", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (r == DialogResult.Yes)
                Launch(Path.Combine(target, "Phone Cam 2.exe"), target);
        }
        return true;
    }

    static void WriteResource(string destPath, string resName)
    {
        Assembly asm = Assembly.GetExecutingAssembly();
        using (Stream s = asm.GetManifestResourceStream(resName))
        {
            if (s == null) throw new Exception("внутренний ресурс не найден: " + resName);
            using (FileStream f = new FileStream(destPath, FileMode.Create, FileAccess.Write))
                s.CopyTo(f);
        }
    }

    static void RegisterCamera(string target)
    {
        string dst64 = Path.Combine(target, "dll", "obs-virtualcam-module64.dll");
        string dst32 = Path.Combine(target, "dll", "obs-virtualcam-module32.dll");
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\CLSID\" + Clsid))
            k.SetValue(null, CamName);
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\CLSID\" + Clsid + @"\InprocServer32"))
        {
            k.SetValue(null, dst64);
            k.SetValue("ThreadingModel", "Both");
        }
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\WOW6432Node\CLSID\" + Clsid))
            k.SetValue(null, CamName);
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\WOW6432Node\CLSID\" + Clsid + @"\InprocServer32"))
        {
            k.SetValue(null, dst32);
            k.SetValue("ThreadingModel", "Both");
        }
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\CLSID\" + CategoryVideoIn + @"\Instance\" + Clsid))
            k.SetValue("FriendlyName", CamName);
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\WOW6432Node\CLSID\" + CategoryVideoIn + @"\Instance\" + Clsid))
            k.SetValue("FriendlyName", CamName);
    }

    // ---------- удаление ----------

    static bool Uninstall(string target, bool silent)
    {
        if (!silent)
        {
            DialogResult r = MessageBox.Show(
                "Удалить Phone Cam 2 полностью?\n\nБудут стёрты все созданные файлы (DLL, exe, страницы), " +
                "запись о камере «" + CamName + "\" в реестре и автозапуск.",
                "Phone Cam 2", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes) return false;
        }

        KillRunningUnder(target);

        // реестр: камера и автозапуск
        TryDeleteKey(@"Software\Classes\CLSID\" + Clsid);
        TryDeleteKey(@"Software\Classes\WOW6432Node\CLSID\" + Clsid);
        TryDeleteKey(@"Software\Classes\CLSID\" + CategoryVideoIn + @"\Instance\" + Clsid);
        TryDeleteKey(@"Software\Classes\WOW6432Node\CLSID\" + CategoryVideoIn + @"\Instance\" + Clsid);
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                k.DeleteValue(RunValueName, false);
        }
        catch { }

        // правило брандмауэра (без прав администратора просто пропустим)
        TryFirewall("delete");

        // ярлыки
        try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Phone Cam 2.lnk")); } catch { }
        try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Phone Cam 2.lnk")); } catch { }

        // файлы: всё, кроме самого себя — себя добьёт отложенная команда cmd
        string self = Application.ExecutablePath;
        DeleteDirExcept(target, self);

        RunHidden("cmd.exe", "/c ping -n 2 127.0.0.1 >nul & del /f /q \"" + self +
            "\" & rmdir /s /q \"" + target + "\"");

        if (!silent)
            MessageBox.Show(
                "Phone Cam 2 удалён: файлы и DLL стёрты, камера убрана из реестра, автозапуск выключен.",
                "Phone Cam 2", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return true;
    }

    static void DeleteDirExcept(string dir, string exceptPath)
    {
        try
        {
            foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (string.Equals(f, exceptPath, StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(f); } catch { }
            }
            foreach (string d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
            {
                try { Directory.Delete(d, false); } catch { }
            }
        }
        catch { }
    }

    // ---------- общее ----------

    static void KillRunningUnder(string target)
    {
        string[] names = { "Phone Cam 2", "Phone Cam 2 server" };
        foreach (string name in names)
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(name); } catch { continue; }
            foreach (Process p in procs)
            {
                try
                {
                    string path = p.MainModule != null ? p.MainModule.FileName : null;
                    if (path == null || !path.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase))
                        continue;
                    p.Kill();
                    p.WaitForExit(3000);
                }
                catch { }
            }
        }
    }

    static void Launch(string exe, string workDir)
    {
        try { Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = workDir }); }
        catch { }
    }

    static void RunHidden(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args);
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }
        catch { }
    }

    static void TryFirewall(string action)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh",
                "advfirewall firewall " + action + " rule name=\"" + RuleName + "\"");
            if (action == "add")
                psi.Arguments += " dir=in action=allow protocol=TCP localport=8443,8444";
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            using (Process p = Process.Start(psi))
                p.WaitForExit(5000);
        }
        catch { }
    }

    static void TryDeleteKey(string path)
    {
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(path, false); }
        catch { }
    }

    // ярлык через WScript.Shell (рефлексия, чтобы не тащить COM-ссылку)
    static void MakeShortcut(string lnkPath, string exePath, string workDir, string iconPath)
    {
        try
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return;
            object shell = Activator.CreateInstance(t);
            object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                new object[] { lnkPath });
            Type st = sc.GetType();
            st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { exePath });
            st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
            st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { iconPath + ",0" });
            st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
        }
        catch { }
    }
}