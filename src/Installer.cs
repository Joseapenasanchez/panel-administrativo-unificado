using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PanelAdministrativoInstaller
{
    public class InstallerForm : Form
    {
        private CheckBox _chkAutoStart;
        private CheckBox _chkDesktop;
        private CheckBox _chkLaunch;
        private Button _btnInstall;
        private ProgressBar _progress;
        private Label _lblStatus;

        public InstallerForm()
        {
            Text = "Instalador — Sistema Gestión";
            Size = new Size(540, 410);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(248, 250, 252);

            Panel header = new Panel
            {
                Dock = DockStyle.Top,
                Height = 92,
                BackColor = Color.FromArgb(15, 23, 42),
                Padding = new Padding(22, 16, 22, 14)
            };

            Label title = new Label
            {
                Text = "Sistema Gestión",
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 15f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(22, 16)
            };

            Label sub = new Label
            {
                Text = "Tesorería · Frigorífico · Compras · Cierre de Mes · Cuentas Corrientes · Personal · Interpases",
                ForeColor = Color.FromArgb(148, 163, 184),
                Font = new Font("Segoe UI", 7.8f, FontStyle.Regular),
                AutoSize = true,
                Location = new Point(22, 50)
            };

            header.Controls.Add(title);
            header.Controls.Add(sub);

            Label info = new Label
            {
                Text = "Este asistente instalará o actualizará Sistema Gestión en esta PC.\n"
                     + "Mantiene todos sus datos, configuraciones y sesiones existentes intactos\n"
                     + "y habilita actualizaciones automáticas para futuras versiones.",
                ForeColor = Color.FromArgb(51, 65, 85),
                Font = new Font("Segoe UI", 9.5f),
                Location = new Point(24, 112),
                Size = new Size(480, 62)
            };

            _chkAutoStart = new CheckBox
            {
                Text = "Iniciar automáticamente en segundo plano al encender la PC (recomendado)",
                Checked = true,
                Font = new Font("Segoe UI", 9.2f),
                Location = new Point(26, 184),
                Size = new Size(470, 24)
            };

            _chkDesktop = new CheckBox
            {
                Text = "Crear acceso directo en el Escritorio y Menú Inicio",
                Checked = true,
                Font = new Font("Segoe UI", 9.2f),
                Location = new Point(26, 212),
                Size = new Size(470, 24)
            };

            _chkLaunch = new CheckBox
            {
                Text = "Abrir Sistema Gestión al finalizar",
                Checked = true,
                Font = new Font("Segoe UI", 9.2f),
                Location = new Point(26, 240),
                Size = new Size(470, 24)
            };

            _progress = new ProgressBar
            {
                Location = new Point(26, 280),
                Size = new Size(472, 18),
                Style = ProgressBarStyle.Continuous
            };

            _lblStatus = new Label
            {
                Text = "Destino: %LOCALAPPDATA%\\PanelAdministrativoUnificado",
                ForeColor = Color.FromArgb(100, 116, 139),
                Font = new Font("Segoe UI", 8.5f),
                Location = new Point(26, 304),
                Size = new Size(472, 22)
            };

            _btnInstall = new Button
            {
                Text = "Instalar / Actualizar",
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                Size = new Size(210, 38),
                Location = new Point(288, 326),
                Cursor = Cursors.Hand
            };
            _btnInstall.FlatAppearance.BorderSize = 0;
            _btnInstall.Click += (s, e) => RunInstall(false);

            Controls.Add(header);
            Controls.Add(info);
            Controls.Add(_chkAutoStart);
            Controls.Add(_chkDesktop);
            Controls.Add(_chkLaunch);
            Controls.Add(_progress);
            Controls.Add(_lblStatus);
            Controls.Add(_btnInstall);
        }

        public static void ExecuteCoreInstall(bool autoStart, bool createShortcuts, bool launchAfter, Action<int, string> onProgress)
        {
            if (onProgress != null) onProgress(10, "Cerrando instancias previas...");
            StopProcessesRobust(new[] { "PanelAdministrativoUnificado", "CuentasMayoristas", "SistemaInterpases" });

            string installDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PanelAdministrativoUnificado");
            Directory.CreateDirectory(installDir);
            CleanupOldFiles(installDir);

            if (onProgress != null) onProgress(35, "Extrayendo aplicación y módulos...");
            string tmpZip = Path.Combine(Path.GetTempPath(), "pau_payload_" + Guid.NewGuid().ToString("N") + ".zip");
            using (Stream res = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
            {
                if (res == null) throw new Exception("No se encontró el paquete interno payload.zip.");
                using (FileStream fs = File.Create(tmpZip)) res.CopyTo(fs);
            }

            try
            {
                using (ZipArchive archive = ZipFile.OpenRead(tmpZip))
                {
                    int totalEntries = Math.Max(1, archive.Entries.Count);
                    int idx = 0;
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        idx++;
                        string destPath = Path.Combine(installDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            Directory.CreateDirectory(destPath);
                        }
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destPath));
                            SafeExtractEntry(entry, destPath);
                        }
                        if (onProgress != null && idx % 15 == 0)
                        {
                            int pct = 35 + (int)((idx * 38.0) / totalEntries);
                            onProgress(pct, "Extrayendo archivos (" + idx + "/" + totalEntries + ")...");
                        }
                    }
                }
            }
            finally
            {
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            }

            string exePath = Path.Combine(installDir, "PanelAdministrativoUnificado.exe");
            string icoPath = Path.Combine(installDir, "assets", "app.ico");

            if (onProgress != null) onProgress(75, "Configurando accesos directos e inicio automático...");
            if (createShortcuts)
            {
                string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                try
                {
                    string oldDesk = Path.Combine(desktopDir, "Panel Administrativo.lnk");
                    if (File.Exists(oldDesk)) File.Delete(oldDesk);
                }
                catch { }
                string desktopLnk = Path.Combine(desktopDir, "Sistema Gestión.lnk");
                CreateShortcut(desktopLnk, exePath, installDir, icoPath, "Sistema Gestión");

                string startMenuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Sistema Gestión");
                Directory.CreateDirectory(startMenuDir);
                string startLnk = Path.Combine(startMenuDir, "Sistema Gestión.lnk");
                CreateShortcut(startLnk, exePath, installDir, icoPath, "Sistema Gestión");
            }

            using (var runKey = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
            {
                if (runKey != null)
                {
                    try { runKey.DeleteValue("SistemaInterpases", false); } catch { }
                    try { runKey.DeleteValue("CuentasMayoristas", false); } catch { }
                    if (autoStart)
                        runKey.SetValue("PanelAdministrativoUnificado", "\"" + exePath + "\" --silent");
                    else
                        runKey.DeleteValue("PanelAdministrativoUnificado", false);
                }
            }

            if (onProgress != null) onProgress(100, "Actualización completada.");

            if (launchAfter)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = installDir,
                    UseShellExecute = true
                });
            }
        }

        private void RunInstall(bool silent)
        {
            _btnInstall.Enabled = false;
            try
            {
                ExecuteCoreInstall(_chkAutoStart.Checked, _chkDesktop.Checked, _chkLaunch.Checked, SetStatus);
                if (!silent)
                {
                    MessageBox.Show(
                        "Sistema Gestión se instaló correctamente.",
                        "Instalación completada",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Error durante la instalación:\n" + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                _btnInstall.Enabled = true;
            }
        }

        private void SetStatus(int pct, string msg)
        {
            _progress.Value = Math.Max(0, Math.Min(100, pct));
            _lblStatus.Text = msg;
            Application.DoEvents();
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
                    using (var tk = Process.Start(psi))
                    {
                        if (tk != null) tk.WaitForExit(3500);
                    }
                }
                catch { }

                try
                {
                    var procs = Process.GetProcessesByName(name);
                    foreach (var p in procs)
                    {
                        if (p.Id == myPid) continue;
                        try { p.Kill(); p.WaitForExit(3000); } catch { }
                    }
                }
                catch { }
            }

            // Esperar hasta 5s a que Windows libere completamente los handles de los ejecutables
            for (int attempt = 0; attempt < 20; attempt++)
            {
                bool anyAlive = false;
                foreach (string name in names)
                {
                    try
                    {
                        var procs = Process.GetProcessesByName(name);
                        foreach (var p in procs)
                        {
                            if (p.Id != myPid && !p.HasExited) { anyAlive = true; break; }
                        }
                    }
                    catch { }
                }
                if (!anyAlive) break;
                Thread.Sleep(250);
            }
            Thread.Sleep(500);
        }

        private static void CleanupOldFiles(string rootDir)
        {
            try
            {
                foreach (string f in Directory.GetFiles(rootDir, "*.old_*", SearchOption.AllDirectories))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        private static void SafeExtractEntry(ZipArchiveEntry entry, string destPath)
        {
            Exception lastEx = null;
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    entry.ExtractToFile(destPath, true);
                    return;
                }
                catch (IOException ex) { lastEx = ex; }
                catch (UnauthorizedAccessException ex) { lastEx = ex; }

                if (i == 1 || i == 4)
                {
                    StopProcessesRobust(new[] { "PanelAdministrativoUnificado", "CuentasMayoristas", "SistemaInterpases" });
                }

                // En Windows, renombrar un .exe/.dll bloqueado permite escribir la versión nueva en su lugar
                if (i >= 1 && File.Exists(destPath))
                {
                    try
                    {
                        string backup = destPath + ".old_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                        File.Move(destPath, backup);
                        entry.ExtractToFile(destPath, true);
                        return;
                    }
                    catch { }
                }
                Thread.Sleep(500);
            }
            throw lastEx ?? new IOException("No se pudo actualizar el archivo: " + destPath);
        }

        private static void CreateShortcut(string lnkPath, string targetPath, string workingDir, string iconPath, string desc)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                dynamic shell = Activator.CreateInstance(shellType);
                dynamic sc = shell.CreateShortcut(lnkPath);
                sc.TargetPath = targetPath;
                sc.WorkingDirectory = workingDir;
                sc.Description = desc;
                if (File.Exists(iconPath)) sc.IconLocation = iconPath + ",0";
                sc.Save();
            }
            catch { }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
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
                    MessageBox.Show("Error aplicando actualización automática:\n" + ex.Message, "Actualización", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new InstallerForm());
        }
    }
}
