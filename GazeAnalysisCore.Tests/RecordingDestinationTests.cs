using System;
using System.IO;
using TobiiEyetrackerAnalysis.Acquisition;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 保存先と名前の決め方の検証。
    /// 利用者が計測前に指定した場所・名前へ、1計測ぶんをまとめて入れる。
    /// </summary>
    public class RecordingDestinationTests
    {
        private const string Fallback = @"C:\app\bin\Debug\data";

        [Fact]
        public void Resolve_UsesTheSpecifiedRootAndName()
        {
            Assert.Equal(@"D:\研究データ\被験者01_較正あり",
                         RecordingDestination.Resolve(@"D:\研究データ", Fallback, "被験者01_較正あり"));
        }

        /// <summary>保存先を指定していなければ既定の場所に置くこと(止めない)。</summary>
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void Resolve_WithoutSaveRoot_FallsBackToTheDefaultLocation(string? saveRoot)
        {
            Assert.Equal(Path.Combine(Fallback, "被験者01"),
                         RecordingDestination.Resolve(saveRoot, Fallback, "被験者01"));
        }

        /// <summary>名前が空でも止めず、既定の名前を使うこと。</summary>
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void SanitizeFolderName_WithEmptyName_UsesTheFallback(string? name)
        {
            Assert.Equal("recording", RecordingDestination.SanitizeFolderName(name));
        }

        /// <summary>
        /// 被験者名や条件名をそのまま打つので、Windows で使えない文字が混じりうる。
        /// 弾かずに置き換える(計測の手を止めないため)。
        /// </summary>
        [Fact]
        public void SanitizeFolderName_ReplacesCharactersWindowsCannotUse()
        {
            Assert.Equal("被験者01_較正あり_2", RecordingDestination.SanitizeFolderName(@"被験者01/較正あり:2"));
            Assert.Equal("a_b_c_d", RecordingDestination.SanitizeFolderName("a<b>c|d"));
        }

        [Fact]
        public void SanitizeFolderName_TrimsSurroundingWhitespace()
        {
            Assert.Equal("被験者01", RecordingDestination.SanitizeFolderName("  被験者01  "));
        }

        /// <summary>
        /// 末尾のピリオドと空白は Windows が勝手に落とす。こちらで落としておかないと、
        /// 作ったフォルダの名前が指定と変わり、探しても見つからなくなる。
        /// </summary>
        [Fact]
        public void SanitizeFolderName_DropsTrailingDotsAndSpacesThatWindowsWouldStrip()
        {
            Assert.Equal("被験者01", RecordingDestination.SanitizeFolderName("被験者01."));
            Assert.Equal("被験者01", RecordingDestination.SanitizeFolderName("被験者01... "));
        }

        /// <summary>使えない文字だけの名前でも、フォルダ名として成立すること。</summary>
        [Fact]
        public void SanitizeFolderName_WithOnlyUnusableCharacters_StillProducesAName()
        {
            string name = RecordingDestination.SanitizeFolderName("...");

            Assert.Equal("recording", name);
            Assert.DoesNotContain(name, new[] { "" });
        }

        [Fact]
        public void Resolve_WithEmptyFallback_Throws()
        {
            Assert.Throws<ArgumentException>(() => RecordingDestination.Resolve(null, "  ", "x"));
        }

        /// <summary>計測前の案内文に、実際の保存先がそのまま出ること。</summary>
        [Fact]
        public void Describe_ShowsTheResolvedFolder()
        {
            string text = RecordingDestination.Describe(@"D:\研究データ", Fallback, "被験者01");

            Assert.Contains(@"D:\研究データ\被験者01", text);
            Assert.DoesNotContain("未指定", text);
        }

        /// <summary>既定の場所を使っていることが案内文で分かること。</summary>
        [Fact]
        public void Describe_WithoutSaveRoot_SaysItIsUsingTheDefault()
        {
            Assert.Contains("未指定", RecordingDestination.Describe(null, Fallback, "被験者01"));
        }
    }
}
