using NUnit.Framework;
using SnVerify.Services.Adb;
using SnVerify.Services.Yme009;

namespace SnVerify.Tests.Services
{
    [TestFixture]
    public class Yme009ShellCommandEvidenceTests
    {
        [Test]
        public void Should_MatchClosed_When_StderrIsExactPhrase()
        {
            var result = ProcessExecutionResult.Failure("Process exited with code 1", "error: closed", 1);

            Assert.That(Yme009ShellCommandEvidence.IsStrictErrorClosed(result), Is.True);
        }

        [Test]
        public void Should_MatchClosed_When_StderrHasSurroundingWhitespace()
        {
            var result = ProcessExecutionResult.Failure("Process exited with code 1", " \r\nerror: closed\t", 1);

            Assert.That(Yme009ShellCommandEvidence.IsStrictErrorClosed(result), Is.True);
        }

        [Test]
        public void Should_MatchClosed_When_StderrCaseDiffers()
        {
            var result = ProcessExecutionResult.Failure("Process exited with code 1", "ERROR: CLOSED", 1);

            Assert.That(Yme009ShellCommandEvidence.IsStrictErrorClosed(result), Is.True);
        }

        [Test]
        public void Should_NotMatchClosed_When_StderrHasExtraText()
        {
            var result = ProcessExecutionResult.Failure("Process exited with code 1", "error: closed extra", 1);

            Assert.That(Yme009ShellCommandEvidence.IsStrictErrorClosed(result), Is.False);
        }

        [Test]
        public void Should_NotMatchClosed_When_StderrHasAnotherLine()
        {
            var result = ProcessExecutionResult.Failure("Process exited with code 1", "error: closed\nextra", 1);

            Assert.That(Yme009ShellCommandEvidence.IsStrictErrorClosed(result), Is.False);
        }

        [Test]
        public void Should_NotMatchClosed_When_OnlyStdoutContainsPhrase()
        {
            var result = ProcessExecutionResult.Success("error: closed");

            Assert.That(result.StandardOutput, Is.EqualTo("error: closed"));
            Assert.That(Yme009ShellCommandEvidence.IsStrictErrorClosed(result), Is.False);
            Assert.That(Yme009ShellCommandEvidence.IsTechnicalSuccess(result), Is.True);
        }

        [Test]
        public void Should_NotMatchClosed_When_StderrIsOrdinaryFailure()
        {
            var result = ProcessExecutionResult.Failure("Process exited with code 1", "error: device offline", 1);

            Assert.That(Yme009ShellCommandEvidence.IsStrictErrorClosed(result), Is.False);
        }
    }
}
