namespace SnVerify.Domain.Product
{
    /// <summary>
    /// YME009 检测任务的持久化状态。只使用这两个明确值。
    /// 历史 Session 的 NULL 不是进行中，也不是已结束。
    /// </summary>
    public static class Yme009SessionStatus
    {
        public const string Running = "Running";

        public const string Completed = "Completed";
    }

    /// <summary>
    /// 一条可恢复的 YME009 进行中任务。身份以内部 SessionId 和 SessionName 为准。
    /// </summary>
    public sealed class Yme009RunningSession
    {
        public Yme009RunningSession(
            int sessionId,
            string sessionName,
            string orderName,
            string projectName,
            string productCode,
            string expectedFileName,
            int recordCount)
        {
            SessionId = sessionId;
            SessionName = sessionName ?? string.Empty;
            OrderName = orderName ?? string.Empty;
            ProjectName = projectName ?? string.Empty;
            ProductCode = productCode ?? string.Empty;
            ExpectedFileName = expectedFileName ?? string.Empty;
            RecordCount = recordCount;
        }

        public int SessionId { get; }

        public string SessionName { get; }

        public string OrderName { get; }

        public string ProjectName { get; }

        public string ProductCode { get; }

        public string ExpectedFileName { get; }

        public int RecordCount { get; }
    }

    /// <summary>
    /// 创建 YME009 进行中任务前，在存储锁内得到的结果。
    /// </summary>
    public enum Yme009RunningAdmissionKind
    {
        /// <summary>当前没有进行中任务，新任务已写入。</summary>
        Created,

        /// <summary>已经有唯一进行中任务，没有写入新任务。</summary>
        Existing,

        /// <summary>存在多条进行中任务，没有选择，也没有写入。</summary>
        Conflict
    }

    /// <summary>
    /// YME009 进行中任务的准入结果。Existing 携带原任务，Conflict 不携带被选中的任务。
    /// </summary>
    public sealed class Yme009RunningAdmission
    {
        private Yme009RunningAdmission(
            Yme009RunningAdmissionKind kind,
            int sessionId,
            string sessionName,
            Yme009RunningSession existing)
        {
            Kind = kind;
            SessionId = sessionId;
            SessionName = sessionName ?? string.Empty;
            Session = existing;
        }

        public static Yme009RunningAdmission Created(int sessionId, string sessionName)
        {
            return new Yme009RunningAdmission(Yme009RunningAdmissionKind.Created, sessionId, sessionName, null);
        }

        public static Yme009RunningAdmission Existing(Yme009RunningSession existing)
        {
            if (existing == null)
                throw new System.ArgumentNullException(nameof(existing));
            return new Yme009RunningAdmission(
                Yme009RunningAdmissionKind.Existing,
                existing.SessionId,
                existing.SessionName,
                existing);
        }

        public static Yme009RunningAdmission Conflict()
        {
            return new Yme009RunningAdmission(Yme009RunningAdmissionKind.Conflict, 0, string.Empty, null);
        }

        public Yme009RunningAdmissionKind Kind { get; }

        public int SessionId { get; }

        public string SessionName { get; }

        public Yme009RunningSession Session { get; }
    }
}
