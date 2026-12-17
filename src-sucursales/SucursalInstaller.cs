using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SucursalInterpasesInstaller
{
    public class InstallerForm : Form
    {
        private CheckBox _chkAuto;
        private CheckBox _chkDesk;
        private Button _btn;
        private ProgressBar _bar;

        public InstallerForm()
        {
            Text = "Instalador — Sistema Interpases";
            Size = new Size(500, 340);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(248, 250, 252);

            Panel head = new Panel { Dock = DockStyle.Top, Height = 82, BackColor = Color.FromArgb(15, 23, 42) };
            head.Controls.Add(new Label { Text = "Sistema Interpases", ForeColor = Color.White, Font = new Font("Segoe UI", 14.5f, FontStyle.Bold), AutoSize = true, Location = new Point(22, 16) });
            head.Controls.Add(new Label { Text = "Envío y recepción entre sucursales y producción", ForeColor = Color.FromArgb(148, 163, 184), Font = new Font("Segoe UI", 8.8f), AutoSize = true, Location = new Point(22, 46) });

            _chkAuto = new CheckBox { Text = "Iniciar automáticamente al encender la PC de la sucursal", Checked = true, Location = new Point(24, 110), Size = new Size(440, 24), Font = new Font("Segoe UI", 9.2f) };
            _chkDesk = new CheckBox { Text = "Crear acceso directo en el Escritorio", Checked = true, Location = new Point(24, 140), Size = new Size(440, 24), Font = new Font("Segoe UI", 9.2f) };
            _bar = new ProgressBar { Location = new Point(24, 186), Size = new Size(436, 18) };
            _btn = new Button { Text = "Instalar en Sucursal", BackColor = Color.FromArgb(37, 99, 235), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 10f, FontStyle.Bold), Size = new Size(190, 38), Location = new Point(270, 224), Cursor = Cursors.Hand };
            _btn.FlatAppearance.BorderSize = 0;
            _btn.Click += (s, e) => Install();

            Controls.Add(head); Controls.Add(_chkAuto); Controls.Add(_chkDesk); Controls.Add(_bar); Controls.Add(_btn);
        }

        public static void ExecuteCoreInstall(bool autoStart, bool createShortcuts, bool launchAfter, Action<int> onProgress)
        {
            if (onProgress != null) onProgress(15);
            StopProcessesRobust(new[] { "InterpasesSucursal", "SistemaInterpases" });

            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SistemaInterpasesApp");
            Directory.CreateDirectory(dir);
            CleanupOldFiles(dir);
            if (onProgress != null) onProgress(45);

            string tmp = Path.Combine(Path.GetTempPath(), "suc_payload_" + Guid.NewGuid().ToString("N") + ".zip");
            using (Stream res = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload_sucursal.zip"))
            using (FileStream fs = File.Create(tmp)) res.CopyTo(fs);

            try
            {
                using (ZipArchive za = ZipFile.OpenRead(tmp))
                {
                    foreach (var en in za.Entries)
                    {
                        string dst = Path.Combine(dir, en.FullName.Replace('/', Path.DirectorySeparatorChar));
                        if (string.IsNullOrEmpty(en.Name)) Directory.CreateDirectory(dst);
                        else { Directory.CreateDirectory(Path.GetDirectoryName(dst)); SafeExtractEntry(en, dst); }
                    }
                }
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
            }

            string exe = Path.Combine(dir, "InterpasesSucursal.exe");
            string ico = Path.Combine(dir, "assets", "interpases.ico");
            if (!File.Exists(ico)) ico = Path.Combine(dir, "assets", "app.ico");
            if (onProgress != null) onProgress(80);

            if (createShortcuts)
            {
                try
                {
                    string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    string oldSc = Path.Combine(desk, "Interpases Sucursal.lnk");
                    if (File.Exists(oldSc)) { try { File.Delete(oldSc); } catch { } }
                    dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                    dynamic sc = sh.CreateShortcut(Path.Combine(desk, "Sistema Interpases.lnk"));
                    sc.TargetPath = exe; sc.WorkingDirectory = dir; if (File.Exists(ico)) sc.IconLocation = ico + ",0"; sc.Save();
                }
                catch { }
            }

            using (var rk = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
            {
                if (rk != null)
                {
                    if (autoStart) rk.SetValue("SistemaInterpasesSucursal", "\"" + exe + "\" --silent");
                    else rk.DeleteValue("SistemaInterpasesSucursal", false);
                }
            }

            if (onProgress != null) onProgress(100);
            if (launchAfter)
            {
                Process.Start(new ProcessStartInfo { FileName = exe, WorkingDirectory = dir, UseShellExecute = true });
            }
        }

        private void Install()
        {
            _btn.Enabled = false;
            try
            {
                ExecuteCoreInstall(_chkAuto.Checked, _chkDesk.Checked, true, (pct) => { _bar.Value = pct; Application.DoEvents(); });
                MessageBox.Show("Sistema Interpases instalado correctamente.", "Instalación completada", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Error: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                _btn.Enabled = true;
            }
        }

        private static void StopProcessesRobust(string[] names)
        {
            int myPid = Process.GetCurrentProcess().Id;
            foreach (string name in names)
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "taskkill.exe",
                        Arguments = "/F /T /IM \"" + name + ".exe\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    using (var tk = Process.Start(psi)) { if (tk != null) tk.WaitForExit(3000); }
                }
                catch { }
                foreach (var pr in Process.GetProcessesByName(name))
                {
                    if (pr.Id == myPid) continue;
                    try { pr.Kill(); pr.WaitForExit(2500); } catch { }
                }
            }
            for (int a = 0; a < 16; a++)
            {
                bool alive = false;
                foreach (string n in names)
                {
                    foreach (var p in Process.GetProcessesByName(n))
                    {
                        if (p.Id != myPid && !p.HasExited) { alive = true; break; }
                    }
                }
                if (!alive) break;
                Thread.Sleep(250);
            }
            Thread.Sleep(400);
        }

        private static void CleanupOldFiles(string dir)
        {
            try { foreach (var f in Directory.GetFiles(dir, "*.old_*", SearchOption.AllDirectories)) { try { File.Delete(f); } catch { } } } catch { }
        }

        private static void SafeExtractEntry(ZipArchiveEntry entry, string destPath)
        {
            Exception lastEx = null;
            for (int i = 0; i < 10; i++)
            {
                try { entry.ExtractToFile(destPath, true); return; }
                catch (IOException ex) { lastEx = ex; }
                catch (UnauthorizedAccessException ex) { lastEx = ex; }
                if (i == 1 || i == 4)
                {
                    StopProcessesRobust(new[] { "InterpasesSucursal", "SistemaInterpases" });
                }
                if (i >= 1 && File.Exists(destPath))
                {
                    try
                    {
                        File.Move(destPath, destPath + ".old_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                        entry.ExtractToFile(destPath, true);
                        return;
                    }
                    catch { }
                }
                Thread.Sleep(500);
            }
            throw lastEx ?? new IOException("No se pudo actualizar: " + destPath);
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool silentUpdate = false;
            if (args != null)
            {
                foreach (string a in args)
                {
                    if (a.Equals("--silent-update", StringComparison.OrdinalIgnoreCase))
                        silentUpdate = true;
                }
            }

            if (silentUpdate)
            {
                try
                {
                    Thread.Sleep(600);
                    InstallerForm.ExecuteCoreInstall(true, true, true, null);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("No se pudo completar la actualización de Interpases Sucursal:\n" + ex.Message, "Error de actualización", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return;
            }

            Application.Run(new InstallerForm());
        }
    }
}
