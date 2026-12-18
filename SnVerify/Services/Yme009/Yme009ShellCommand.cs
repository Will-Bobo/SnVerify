using System;
using SnVerify.Domain.Product;
using SnVerify.Services.Adb;

namespace SnVerify.Services.Yme009
{
    /// <summary>
    /// 一次属性命令的原始进程结果，以及按既有规则映射后的字段。两者同时保留。
    /// </summary>
    public sealed class Yme009FieldCommandResult
    {
        public Yme009FieldCommandResult(ProcessExecutionResult execution, Yme009FieldRaw field)
        {
            Execution = execution;
            Field = field ?? throw new ArgumentNullException(nameof(field));
        }

        public ProcessExecutionResult Execution { get; }

        public Yme009FieldRaw Field { get; }
    }

    /// <summary>
    /// Shell 技术成功与严格 error: closed 判断。不解释属性业务值，也不改写进程结果。
    /// </summary>
    public static class Yme009ShellCommandEvidence
    {
        public static bool IsTechnicalSuccess(ProcessExecutionResult result)
        {
            return result != null && result.IsSuccess && result.ExitCode == 0 && !result.IsTimeout;
        }

        public static bool IsStrictErrorClosed(ProcessExecutionResult result)
        {
            if (result == null)
                return false;

            var stderr = result.StandardError ?? string.Empty;
            return stderr.Trim().Equals("error: closed", StringComparison.OrdinalIgnoreCase);
        }
    }
}
