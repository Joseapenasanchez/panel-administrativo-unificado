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
            Text = "Instalador — Interpases para Sucursales";
            Size = new Size(500, 340);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(248, 250, 252);

            Panel head = new Panel { Dock = DockStyle.Top, Height = 82, BackColor = Color.FromArgb(15, 23, 42) };
            head.Controls.Add(new Label { Text = "Sistema de Interpases — Sucursal", ForeColor = Color.White, Font = new Font("Segoe UI", 13.5f, FontStyle.Bold), AutoSize = true, Location = new Point(22, 16) });
            head.Controls.Add(new Label { Text = "Envío y recepción entre sucursales y producción (sin módulo administrativo)", ForeColor = Color.FromArgb(148, 163, 184), Font = new Font("Segoe UI", 8.5f), AutoSize = true, Location = new Point(22, 46) });

            _chkAuto = new CheckBox { Text = "Iniciar automáticamente al encender la PC de la sucursal", Checked = true, Location = new Point(24, 110), Size = new Size(440, 24), Font = new Font("Segoe UI", 9.2f) };
            _chkDesk = new CheckBox { Text = "Crear acceso directo en el Escritorio", Checked = true, Location = new Point(24, 140), Size = new Size(440, 24), Font = new Font("Segoe UI", 9.2f) };
            _bar = new ProgressBar { Location = new Point(24, 186), Size = new Size(436, 18) };
            _btn = new Button { Text = "Instalar en Sucursal", BackColor = Color.FromArgb(37, 99, 235), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 10f, FontStyle.Bold), Size = new Size(190, 38), Location = new Point(270, 224), Cursor = Cursors.Hand };
            _btn.FlatAppearance.BorderSize = 0;
            _btn.Click += (s, e) => Install();

            Controls.Add(head); Controls.Add(_chkAuto); Controls.Add(_chkDesk); Controls.Add(_bar); Controls.Add(_btn);
        }

        private void Install()
        {
            _btn.Enabled = false;
            try
            {
                _bar.Value = 15;
                foreach (string p in new[] { "InterpasesSucursal", "SistemaInterpases" })
                {
                    foreach (var pr in Process.GetProcessesByName(p)) { try { pr.Kill(); pr.WaitForExit(2000); } catch { } }
                }
                Thread.Sleep(600);

                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SistemaInterpasesApp");
                Directory.CreateDirectory(dir);
                _bar.Value = 45;

                string tmp = Path.Combine(Path.GetTempPath(), "suc_payload_" + Guid.NewGuid().ToString("N") + ".zip");
                using (Stream res = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload_sucursal.zip"))
                using (FileStream fs = File.Create(tmp)) res.CopyTo(fs);

                using (ZipArchive za = ZipFile.OpenRead(tmp))
                {
                    foreach (var en in za.Entries)
                    {
                        string dst = Path.Combine(dir, en.FullName.Replace('/', Path.DirectorySeparatorChar));
                        if (string.IsNullOrEmpty(en.Name)) Directory.CreateDirectory(dst);
                        else { Directory.CreateDirectory(Path.GetDirectoryName(dst)); en.ExtractToFile(dst, true); }
                    }
                }
                try { File.Delete(tmp); } catch { }

                string exe = Path.Combine(dir, "InterpasesSucursal.exe");
                string ico = Path.Combine(dir, "assets", "app.ico");
                _bar.Value = 80;

                if (_chkDesk.Checked)
                {
                    try
                    {
                        dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                        dynamic sc = sh.CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Interpases Sucursal.lnk"));
                        sc.TargetPath = exe; sc.WorkingDirectory = dir; if (File.Exists(ico)) sc.IconLocation = ico + ",0"; sc.Save();
                    }
                    catch { }
                }

                using (var rk = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (rk != null)
                    {
                        if (_chkAuto.Checked) rk.SetValue("SistemaInterpasesSucursal", "\"" + exe + "\" --silent");
                        else rk.DeleteValue("SistemaInterpasesSucursal", false);
                    }
                }

                _bar.Value = 100;
                Process.Start(new ProcessStartInfo { FileName = exe, WorkingDirectory = dir, UseShellExecute = true });
                MessageBox.Show("Sistema de Interpases para Sucursal instalado correctamente.", "Instalación completada", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Error: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                _btn.Enabled = true;
            }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new InstallerForm());
        }
    }
}
