using Yitter.IdGenerator;

namespace SData.Infra.Services;

/// <summary>
/// 默认 id 生成器（Yitter 雪花算法）.
/// </summary>
public class DefaultIdProvider : IIdProvider
{
    private static readonly Dictionary<ushort, DefaultIdGenerator> Generators = new();
    private readonly DefaultIdGenerator _generator;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultIdProvider"/> class.
    /// </summary>
    /// <param name="workId">机器 id.</param>
    public DefaultIdProvider(ushort workId)
    {
        lock (Generators)
        {
            if (!Generators.TryGetValue(workId, out var generator))
            {
                generator = new DefaultIdGenerator(new IdGeneratorOptions(workId));
                Generators.Add(workId, generator);
            }

            _generator = generator;
        }
    }

    /// <inheritdoc/>
    public long GetLongId()
    {
        lock (_generator)
        {
            return _generator.NewLong();
        }
    }
}
