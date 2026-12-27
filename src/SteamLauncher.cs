using System;
using System.Drawing;
using System.Windows.Forms;

namespace VRMirrorTools
{
    internal static class SteamLauncher
    {
        internal static void ShowFor(Form owner, Settings settings)
        {
            using var dialog = new Form {
                Text = "Launch through Steam", StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(540, 510), MinimumSize = new Size(560, 450),
                AutoScaleMode = AutoScaleMode.Dpi, Font = owner.Font,
                BackColor = StudioTheme.Canvas, ForeColor = StudioTheme.Text
            };
            dialog.HandleCreated += (_, _) => StudioTheme.Caption(dialog.Handle);
            var panel = new FlowLayoutPanel {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, AutoScroll = true, Padding = new Padding(16)
            };
            dialog.Controls.Add(panel);
            void Note(string text) => panel.Controls.Add(new Label {
                AutoSize = true, MaximumSize = new Size(470,0), Text = text,
                UseMnemonic = false, Margin = new Padding(3,8,3,6)
            });
            Note("1. Paste this into the game's Steam Properties → General → Launch Options. Keep game arguments after %command%.");
            var command = new TextBox {
                Multiline = true, Width = 470, Height = 68, ScrollBars = ScrollBars.Vertical,
                ReadOnly = true, Text = OpenXrLauncher.SteamOptions
            };
            panel.Controls.Add(command);
            var copy = new Button { AutoSize = true, Text = "Copy launch option" };
            copy.Click += (_,_) => {
                try { Clipboard.SetText(command.Text); copy.Text = "Copied"; }
                catch (Exception ex) { MessageBox.Show(dialog,ex.Message,"Clipboard"); }
            };
            panel.Controls.Add(copy);
            Note("2. Enter the App ID from the Steam store URL (the number after /app/). Select the game's OpenXR and D3D11 modes if prompted.");
            var id = new TextBox { Width = 160, PlaceholderText = "Steam App ID",
                Text = settings.SteamAppId == 0 ? "" : settings.SteamAppId.ToString() };
            var launch = new Button { AutoSize = true, Text = "Launch via Steam" };
            launch.Click += (_,_) => {
                if (!uint.TryParse(id.Text,out var value) || value == 0)
                {
                    MessageBox.Show(dialog,"Enter a positive numeric App ID.","Steam");
                    return;
                }
                settings.SteamAppId = value;
                dialog.Close();
                OpenXrLauncher.LaunchSteam(value);
            };
            var row = new FlowLayoutPanel { AutoSize = true };
            var provider = new CheckBox { AutoSize=true, Text="Force OpenXR flags" };
            provider.CheckedChanged += (_,_) => command.Text=provider.Checked
                ? OpenXrLauncher.SteamOptions.Replace("--steam-openxr ", "--steam-openxr-hmd ")
                : OpenXrLauncher.SteamOptions;
            row.Controls.AddRange(new Control[] { id, provider, launch });
            panel.Controls.Add(row);
            Note("Only force flags for games supporting -vr -hmd=OpenXR. Copy the updated command into Steam launch options.");

            Note("Restore your original launch options before moving or deleting VMT. Only use this with games that allow API layers.");
            StudioTheme.Apply(panel);
            dialog.ShowDialog(owner);
        }
    }
}
