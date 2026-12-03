using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace EyeContact
{
    /// <summary>
    /// 患者さんに読み上げる文の枠。文を大きく出し、🔊 で読み上げ、「✏ 文を変える」でその場で書きかえて残せる
    /// (設定の PatientScriptOverrides。次からもその文を使う)。「決まった文に戻す」で元に戻る。
    /// </summary>
    public static class ScriptCard
    {
        private static readonly RuleSpeaker Speaker = new();

        /// <param name="key">PatientScripts のキー。</param>
        /// <param name="defaultText">決まった文(変えていないときに使う)。</param>
        /// <param name="speak">読み上げ。null なら、この枠の 🔊 で読む。</param>
        /// <param name="onChanged">文を変えた・戻したあとに呼ぶ(画面を作り直すなど)。</param>
        public static Border Create(string key, Func<string> defaultText, string heading, Func<string, Task<string?>>? speak = null,
                                    Action? onChanged = null, double fontSize = 24, Action<TextBlock>? bodyCreated = null)
        {
            var title = Ui.Text("", 17, Ui.DimBrush);
            var body = Ui.Text("", fontSize, Brushes.White);
            var status = Ui.Text("", 16, Ui.DimBrush);
            bodyCreated?.Invoke(body);

            var editor = new TextBox
            {
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontSize = 20, MinHeight = 90,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 6),
            };

            Button speakButton = null!, editButton = null!, saveButton = null!, cancelButton = null!, resetButton = null!;

            void Refresh()
            {
                bool changed = PatientScripts.IsChanged(key);
                title.Text = heading + (changed ? "(変えた文)" : "");
                body.Text = PatientScripts.Get(key, defaultText());
                resetButton.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
            }

            void SetEditing(bool on)
            {
                editor.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                body.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
                saveButton.Visibility = cancelButton.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                speakButton.Visibility = editButton.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
                if (on) { editor.Text = PatientScripts.Get(key, defaultText()); editor.Focus(); editor.CaretIndex = editor.Text.Length; }
            }

            speakButton = Ui.Sub("🔊 読み上げる", async () =>
            {
                string text = PatientScripts.Get(key, defaultText());
                string? err;
                if (speak != null) err = await speak(text);
                else if (Speaker.IsSpeaking) { Speaker.Stop(); return; }
                else err = await Speaker.SpeakAsync(text.Replace(" ", ""), 0.8);
                status.Text = err ?? "";
            });
            editButton = Ui.Sub("✏ 文を変える", () => SetEditing(true));
            saveButton = Ui.Sub("✔ この文にする", () =>
            {
                PatientScripts.Set(key, editor.Text, defaultText());
                SetEditing(false);
                Refresh();
                status.Text = "文を変えました(次からもこの文を使います)。";
                onChanged?.Invoke();
            });
            cancelButton = Ui.Sub("やめる", () => SetEditing(false));
            resetButton = Ui.Sub("↺ 決まった文に戻す", () =>
            {
                PatientScripts.Set(key, null, defaultText());
                Refresh();
                status.Text = "決まった文に戻しました。";
                onChanged?.Invoke();
            });
            saveButton.Visibility = cancelButton.Visibility = Visibility.Collapsed;

            Refresh();
            return Ui.Card(Ui.Stack(title, body, editor, Ui.Row(speakButton, editButton, saveButton, cancelButton, resetButton), status));
        }
    }
}
