using Grimoire.Botting;
using Grimoire.Clients;
using Grimoire.Game;
using Grimoire.Game.Data;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace Grimoire.UI
{
    /// <summary>
    /// Standalone auto attack bar shown above the classic upper toolbar. The
    /// skill rotation is shared by all clients; each client has its own runner
    /// so switching tabs never moves a running rotation to another client.
    /// </summary>
    public partial class Root
    {
        private const int AutoAttackBarHeight = 28;

        private static readonly Color AutoAttackBorderColor = Color.FromArgb(76, 56, 98);
        private static readonly Color AutoAttackActiveColor = Color.FromArgb(68, 52, 84);
        private static readonly Color AutoAttackFieldColor = Color.FromArgb(36, 40, 50);

        private static readonly string[] AutoAttackSkillLabels = { "A", "1", "2", "3", "4", "P" };
        private static readonly string[] AutoAttackSkillDescriptions =
        {
            "Auto attack (skill 0)",
            "Skill 1",
            "Skill 2",
            "Skill 3",
            "Skill 4",
            "Potion slot (skill 5)"
        };

        private readonly Dictionary<ClientSession, AutoAttackRunner> autoAttackRunners =
            new Dictionary<ClientSession, AutoAttackRunner>();

        private AutoAttackProfile autoAttackProfile;
        private Panel autoAttackPanel;
        private Button btnAutoAttackToggle;
        private Label lblAutoAttackSequence;
        private Label lblAutoAttackStatus;
        private NumericUpDown nudAutoAttackDelay;
        private CheckBox chkAutoAttackTarget;
        private CheckBox chkAutoAttackSkipCooldown;
        private ToolTip autoAttackToolTip;
        private bool isBindingAutoAttack;

        private void InitializeAutoAttackBar()
        {
            autoAttackProfile = AutoAttackProfile.Load();
            autoAttackToolTip = new ToolTip(components);

            autoAttackPanel = new Panel
            {
                AccessibleName = "Auto attack",
                BackColor = ToolboxBackgroundColor,
                Dock = DockStyle.Top,
                Height = AutoAttackBarHeight,
                Name = "autoAttackPanel",
                TabIndex = 0
            };
            autoAttackPanel.Paint += AutoAttackPanel_Paint;

            FlowLayoutPanel layout = new FlowLayoutPanel
            {
                BackColor = ToolboxBackgroundColor,
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = Padding.Empty,
                Padding = new Padding(4, 3, 4, 2),
                WrapContents = false
            };

            btnAutoAttackToggle = CreateAutoAttackButton("Auto Attack: Off", 120, "Start or stop auto attack on the selected client");
            btnAutoAttackToggle.Click += AutoAttackToggle_Click;
            layout.Controls.Add(btnAutoAttackToggle);

            layout.Controls.Add(CreateAutoAttackLabel("Add:", 34));
            for (int index = AutoAttackProfile.MinSkillIndex; index <= AutoAttackProfile.MaxSkillIndex; index++)
            {
                int skillIndex = index;
                Button skillButton = CreateAutoAttackButton(
                    AutoAttackSkillLabels[skillIndex],
                    24,
                    "Add " + AutoAttackSkillDescriptions[skillIndex] + " to the sequence");
                skillButton.AccessibleName = "Add " + AutoAttackSkillDescriptions[skillIndex];
                skillButton.Margin = new Padding(0, 0, 2, 0);
                skillButton.Click += delegate { AppendAutoAttackStep(skillIndex); };
                skillButton.MouseEnter += delegate { RefreshAutoAttackSkillToolTip(skillButton, skillIndex); };
                layout.Controls.Add(skillButton);
            }

            lblAutoAttackSequence = CreateAutoAttackLabel(string.Empty, 180);
            lblAutoAttackSequence.AutoEllipsis = true;
            lblAutoAttackSequence.ForeColor = Color.White;
            lblAutoAttackSequence.Margin = new Padding(6, 0, 2, 0);
            layout.Controls.Add(lblAutoAttackSequence);

            Button undoButton = CreateAutoAttackButton("⌫", 26, "Remove the last step");
            undoButton.AccessibleName = "Remove the last step";
            undoButton.Click += delegate { RemoveLastAutoAttackStep(); };
            layout.Controls.Add(undoButton);

            Button clearButton = CreateAutoAttackButton("✕", 26, "Clear the sequence");
            clearButton.AccessibleName = "Clear the sequence";
            clearButton.Click += delegate { ClearAutoAttackSteps(); };
            layout.Controls.Add(clearButton);

            layout.Controls.Add(CreateAutoAttackLabel("Delay ms", 54));
            nudAutoAttackDelay = new NumericUpDown
            {
                AccessibleName = "Delay after each skill in milliseconds",
                BackColor = AutoAttackFieldColor,
                BorderStyle = BorderStyle.FixedSingle,
                ForeColor = Color.Gainsboro,
                Increment = 50,
                Margin = new Padding(0, 1, 2, 0),
                Maximum = AutoAttackProfile.MaxDelayMs,
                Minimum = AutoAttackProfile.MinDelayMs,
                Width = 58
            };
            autoAttackToolTip.SetToolTip(nudAutoAttackDelay, "Pause after each skill, in milliseconds");
            nudAutoAttackDelay.ValueChanged += AutoAttackDelay_ValueChanged;
            layout.Controls.Add(nudAutoAttackDelay);

            chkAutoAttackTarget = new CheckBox
            {
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.Gainsboro,
                Margin = new Padding(4, 3, 4, 0),
                Text = "Auto-target"
            };
            autoAttackToolTip.SetToolTip(chkAutoAttackTarget, "Target the first living monster in the cell when nothing is targeted");
            chkAutoAttackTarget.CheckedChanged += AutoAttackTarget_CheckedChanged;
            layout.Controls.Add(chkAutoAttackTarget);

            chkAutoAttackSkipCooldown = new CheckBox
            {
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.Gainsboro,
                Margin = new Padding(0, 3, 4, 0),
                Text = "No cooldown wait"
            };
            autoAttackToolTip.SetToolTip(
                chkAutoAttackSkipCooldown,
                "Don't wait for skills to come off cooldown. Skills that aren't ready are skipped and the sequence moves on.");
            chkAutoAttackSkipCooldown.CheckedChanged += AutoAttackSkipCooldown_CheckedChanged;
            layout.Controls.Add(chkAutoAttackSkipCooldown);

            lblAutoAttackStatus = CreateAutoAttackLabel(string.Empty, 110);
            lblAutoAttackStatus.AutoEllipsis = true;
            lblAutoAttackStatus.ForeColor = Color.DarkGray;
            layout.Controls.Add(lblAutoAttackStatus);

            autoAttackPanel.Controls.Add(layout);

            // Grow the upper toolbar and dock the bar above the menu strip. The
            // header toggle and modern shell already hide panel1 as a unit.
            panel1.Height += AutoAttackBarHeight;
            rtbPing.Top += AutoAttackBarHeight;
            panel1.Controls.Add(autoAttackPanel);
            autoAttackPanel.SendToBack();

            clientSessions.ActiveSessionChanged += AutoAttack_ActiveSessionChanged;
            clientSessions.SessionRemoving += AutoAttack_SessionRemoving;
            FormClosed += AutoAttack_FormClosed;

            BindAutoAttackProfile();
            UpdateAutoAttackToggle();
        }

        private Button CreateAutoAttackButton(string text, int width, string toolTip)
        {
            Button button = new Button
            {
                BackColor = ToolboxBackgroundColor,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.25F, FontStyle.Bold),
                ForeColor = Color.MediumPurple,
                Height = 22,
                Margin = new Padding(0, 0, 4, 0),
                Padding = Padding.Empty,
                TabStop = true,
                Text = text,
                UseVisualStyleBackColor = false,
                Width = width
            };
            button.FlatAppearance.BorderColor = AutoAttackBorderColor;
            button.FlatAppearance.MouseDownBackColor = AutoAttackActiveColor;
            button.FlatAppearance.MouseOverBackColor = QuickBotHoverColor;
            autoAttackToolTip.SetToolTip(button, toolTip);
            return button;
        }

        private static Label CreateAutoAttackLabel(string text, int width)
        {
            return new Label
            {
                AutoSize = false,
                ForeColor = Color.Gainsboro,
                Height = 22,
                Margin = new Padding(2, 0, 2, 0),
                Text = text,
                TextAlign = ContentAlignment.MiddleLeft,
                Width = width
            };
        }

        private void AutoAttackPanel_Paint(object sender, PaintEventArgs e)
        {
            using (Pen separator = new Pen(AutoAttackBorderColor))
            {
                int y = autoAttackPanel.ClientSize.Height - 1;
                e.Graphics.DrawLine(separator, 0, y, autoAttackPanel.ClientSize.Width, y);
            }
        }

        private void BindAutoAttackProfile()
        {
            isBindingAutoAttack = true;
            try
            {
                nudAutoAttackDelay.Value = autoAttackProfile.DelayMs;
                chkAutoAttackTarget.Checked = autoAttackProfile.AutoTarget;
                chkAutoAttackSkipCooldown.Checked = autoAttackProfile.SkipCooldownWait;
                string sequence = autoAttackProfile.Sequence.Count == 0
                    ? "Sequence: (empty, add skills)"
                    : "Sequence: " + string.Join(" → ", autoAttackProfile.Sequence.Select(FormatAutoAttackStep));
                lblAutoAttackSequence.Text = sequence;
                autoAttackToolTip.SetToolTip(lblAutoAttackSequence, sequence);
            }
            finally
            {
                isBindingAutoAttack = false;
            }
        }

        private static string FormatAutoAttackStep(int index)
        {
            return index >= 0 && index < AutoAttackSkillLabels.Length
                ? AutoAttackSkillLabels[index]
                : index.ToString(CultureInfo.InvariantCulture);
        }

        private void AppendAutoAttackStep(int index)
        {
            if (autoAttackProfile.Sequence.Count >= AutoAttackProfile.MaxSteps)
            {
                ShowAutoAttackNotice("A sequence can have up to " + AutoAttackProfile.MaxSteps + " steps.");
                return;
            }
            autoAttackProfile.Sequence.Add(index);
            CommitAutoAttackProfile();
        }

        private void RemoveLastAutoAttackStep()
        {
            if (autoAttackProfile.Sequence.Count == 0)
                return;
            autoAttackProfile.Sequence.RemoveAt(autoAttackProfile.Sequence.Count - 1);
            CommitAutoAttackProfile();
        }

        private void ClearAutoAttackSteps()
        {
            if (autoAttackProfile.Sequence.Count == 0)
                return;
            autoAttackProfile.Sequence.Clear();
            CommitAutoAttackProfile();
        }

        private void AutoAttackDelay_ValueChanged(object sender, EventArgs e)
        {
            if (isBindingAutoAttack)
                return;
            autoAttackProfile.DelayMs = (int)nudAutoAttackDelay.Value;
            CommitAutoAttackProfile();
        }

        private void AutoAttackTarget_CheckedChanged(object sender, EventArgs e)
        {
            if (isBindingAutoAttack)
                return;
            autoAttackProfile.AutoTarget = chkAutoAttackTarget.Checked;
            CommitAutoAttackProfile();
        }

        private void AutoAttackSkipCooldown_CheckedChanged(object sender, EventArgs e)
        {
            if (isBindingAutoAttack)
                return;
            autoAttackProfile.SkipCooldownWait = chkAutoAttackSkipCooldown.Checked;
            CommitAutoAttackProfile();
        }

        private void CommitAutoAttackProfile()
        {
            try
            {
                autoAttackProfile.Save();
            }
            catch (Exception exception) when (exception is System.IO.IOException || exception is UnauthorizedAccessException)
            {
                ShowAutoAttackNotice("The auto attack sequence could not be saved.");
            }
            BindAutoAttackProfile();

            // Running rotations use a snapshot, so restart them with the edit.
            foreach (AutoAttackRunner runner in autoAttackRunners.Values.Where(r => r.IsRunning).ToList())
            {
                runner.Stop();
                runner.Start(autoAttackProfile);
            }
            UpdateAutoAttackToggle();
        }

        private void AutoAttackToggle_Click(object sender, EventArgs e)
        {
            ClientSession session = CaptureActiveSession();
            if (session == null)
            {
                ShowAutoAttackNotice("Open an AQW client first.");
                return;
            }

            AutoAttackRunner runner = GetAutoAttackRunner(session);
            if (runner.IsRunning)
            {
                runner.Stop();
            }
            else if (autoAttackProfile.Sequence.Count == 0)
            {
                ShowAutoAttackNotice("Add at least one skill to the sequence.");
            }
            else
            {
                runner.Start(autoAttackProfile);
            }
            UpdateAutoAttackToggle();
        }

        private AutoAttackRunner GetAutoAttackRunner(ClientSession session)
        {
            if (!autoAttackRunners.TryGetValue(session, out AutoAttackRunner runner))
            {
                runner = new AutoAttackRunner(session);
                runner.StatusChanged += AutoAttackRunner_StatusChanged;
                autoAttackRunners.Add(session, runner);
            }
            return runner;
        }

        private void AutoAttackRunner_StatusChanged(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing || !IsHandleCreated)
                return;
            try
            {
                BeginInvoke(new Action(UpdateAutoAttackToggle));
            }
            catch (InvalidOperationException)
            {
                // The window is closing.
            }
        }

        private void UpdateAutoAttackToggle()
        {
            if (btnAutoAttackToggle == null || btnAutoAttackToggle.IsDisposed)
                return;

            ClientSession session = CaptureActiveSession();
            AutoAttackRunner runner = null;
            if (session != null)
                autoAttackRunners.TryGetValue(session, out runner);

            bool running = runner != null && runner.IsRunning;
            btnAutoAttackToggle.Text = running ? "Auto Attack: On" : "Auto Attack: Off";
            btnAutoAttackToggle.BackColor = running ? AutoAttackActiveColor : ToolboxBackgroundColor;
            btnAutoAttackToggle.ForeColor = running ? Color.White : Color.MediumPurple;
            btnAutoAttackToggle.AccessibleName = running ? "Stop auto attack" : "Start auto attack";

            string status = running ? runner.Status : string.Empty;
            lblAutoAttackStatus.Text = status;
            autoAttackToolTip.SetToolTip(lblAutoAttackStatus, status);
        }

        private void RefreshAutoAttackSkillToolTip(Button button, int index)
        {
            string description = AutoAttackSkillDescriptions[index];
            ClientSession session = CaptureActiveSession();
            if (session != null && session.GameState.IsLoggedIn)
            {
                try
                {
                    using (ClientSessionContext.Push(session))
                    {
                        string name = Skill.GetSkillName(index.ToString(CultureInfo.InvariantCulture));
                        if (!string.IsNullOrWhiteSpace(name))
                            description += ": " + name.Trim().Trim('"');
                    }
                }
                catch (Exception)
                {
                    // Skill names are cosmetic; keep the generic description.
                }
            }
            autoAttackToolTip.SetToolTip(button, "Add " + description + " to the sequence");
        }

        private void ShowAutoAttackNotice(string message)
        {
            lblAutoAttackStatus.Text = message;
            autoAttackToolTip.SetToolTip(lblAutoAttackStatus, message);
        }

        private void AutoAttack_ActiveSessionChanged(object sender, ActiveClientSessionChangedEventArgs e)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(UpdateAutoAttackToggle));
                return;
            }
            UpdateAutoAttackToggle();
        }

        private void AutoAttack_SessionRemoving(object sender, ClientSessionEventArgs e)
        {
            if (e.Session != null && autoAttackRunners.TryGetValue(e.Session, out AutoAttackRunner runner))
            {
                autoAttackRunners.Remove(e.Session);
                runner.StatusChanged -= AutoAttackRunner_StatusChanged;
                runner.Dispose();
            }
        }

        private void AutoAttack_FormClosed(object sender, FormClosedEventArgs e)
        {
            foreach (AutoAttackRunner runner in autoAttackRunners.Values)
            {
                runner.StatusChanged -= AutoAttackRunner_StatusChanged;
                runner.Dispose();
            }
            autoAttackRunners.Clear();
        }
    }
}
