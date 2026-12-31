using System.Runtime.CompilerServices;

namespace Chitalium.Core;

/// <summary>
/// „Асинхронните“ методи на SQLite всъщност работят в извикващата нишка. Затова тежките четения започват с
/// <c>await Background.Switch();</c> – продължават извън нишката на интерфейса, а извикалият се връща в нея след своя await.
/// Без контекст за синхронизация (тестове, фонови задачи) не прави нищо.
/// </summary>
public static class Background
{
    public static Switcher Switch() => default;

    public readonly struct Switcher : ICriticalNotifyCompletion
    {
        public Switcher GetAwaiter() => this;
        public bool IsCompleted => SynchronizationContext.Current is null;
        public void OnCompleted(Action continuation) => ThreadPool.QueueUserWorkItem(static s => ((Action)s!)(), continuation);
        public void UnsafeOnCompleted(Action continuation) => ThreadPool.UnsafeQueueUserWorkItem(static s => ((Action)s!)(), continuation);
        public void GetResult() { }
    }
}
