namespace EyeContact
{
    /// <summary>
    /// 患者さんへの伝え方(読み上げる文・教示文)を 1 か所に決めておく(試用で「伝え方をマニュアルで統一したい」と指摘されたため)。
    /// 計測の画面に出して 🔊 で読み上げ、説明書(docs/manual)にも同じ文を載せる。
    /// ゲームの読み上げる文は、患者の画面に出ているルールの文そのもの(TrainingScreen.RulesText)。
    /// 専門の言葉(AOI・較正・ターゲットなど)は使わず、短く、区切りを空けて書く。
    /// </summary>
    public static class PatientScripts
    {
        /// <summary>計測の種類ごとの教示文(患者さんに読み上げる文)。</summary>
        public static string Measure(string kindKey, bool withQuestions = false) => kindKey switch
        {
            "face" or "silent" or "talk" when withQuestions || kindKey == "talk" => "これから いくつか 質問を します。私の 顔を 見ながら 答えてください。",
            "face" or "silent" => "これから 少しの あいだ、私の 顔を 見ていてください。話さなくて だいじょうぶです。",
            "media" => "画面に 写真や 動画が 出ます。画面を 見ていてください。",
            _ => "ロボットの ソータが 話します。ソータを 見ていてください。",
        };

        /// <summary>視線を合わせるとき(較正)の教示文。</summary>
        public const string Calibration = "画面に 出る 丸を、目で 追ってください。よそ見を しても、また 見れば だいじょうぶです。";

        /// <summary>始まりの合図の前に言う文(計測・ゲーム共通)。</summary>
        public const string BeforeCountdown = "3、2、1 と 数えて、音が 鳴ったら 始まります。";
    }
}
