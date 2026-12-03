namespace AutoMapper.UnitTests.Bug;

/// <summary>
/// Deeply nested sources must never overflow the stack (which terminates the process). Either MaxDepth truncates the
/// result, or the map fails with a catchable <see cref="InsufficientExecutionStackException"/>.
/// GHSA-6vhm-j9h7-f9gh (constructor parameters) and GHSA-gpwp-5797-mjff (derived maps, dictionary and dynamic
/// sources, recursive converters).
/// </summary>
public class DeepRecursionStackGuard
{
    const int Levels = 30000;

    public class Node { public Node Next { get; set; } }
    public class NodeDto { public NodeDto Next { get; set; } }
    public class CtorNode(CtorNode next) { public CtorNode Next { get; } = next; }
    public class CtorNodeDto(CtorNodeDto next) { public CtorNodeDto Next { get; } = next; }
    public class BaseSource { public BaseSource Next { get; set; } }
    public class DerivedSource : BaseSource { }
    public class BaseDestination { public BaseDestination Next { get; set; } }
    public class DerivedDestination : BaseDestination { }

    static IMapper Mapper(Action<IMapperConfigurationExpression> configure) => new MapperConfiguration(configure).CreateMapper();

    /// <summary>Runs on a 1 MB stack, the Windows default, whatever the test runner's threads have.</summary>
    static T OnSmallStack<T>(Func<T> map)
    {
        T result = default;
        Exception error = null;
        var thread = new Thread(() =>
        {
            try { result = map(); }
            catch (Exception ex) { error = ex; }
        }, 1024 * 1024);
        thread.Start();
        thread.Join();
        if (error != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
        return result;
    }

    static int Depth<T>(T root, Func<T, T> next) where T : class
    {
        var depth = 0;
        for (var current = root; current != null; current = next(current))
        {
            depth++;
        }
        return depth;
    }

    static Node Chain()
    {
        var root = new Node();
        var current = root;
        for (var i = 0; i < Levels; i++)
        {
            current = current.Next = new Node();
        }
        return root;
    }

    static CtorNode CtorChain()
    {
        CtorNode root = null;
        for (var i = 0; i <= Levels; i++)
        {
            root = new CtorNode(root);
        }
        return root;
    }

    static BaseSource DerivedChain()
    {
        BaseSource root = new DerivedSource();
        var current = root;
        for (var i = 0; i < Levels; i++)
        {
            current = current.Next = new DerivedSource();
        }
        return root;
    }

    [Fact]
    public void Constructor_parameters_honour_explicit_MaxDepth()
    {
        var mapper = Mapper(c => c.CreateMap<CtorNode, CtorNodeDto>().MaxDepth(10));
        var source = CtorChain();
        Depth(OnSmallStack(() => mapper.Map<CtorNodeDto>(source)), n => n.Next).ShouldBe(10);
    }

    [Fact]
    public void Constructor_parameters_honour_default_MaxDepth()
    {
        var mapper = Mapper(c => c.CreateMap<CtorNode, CtorNodeDto>());
        var source = CtorChain();
        Depth(OnSmallStack(() => mapper.Map<CtorNodeDto>(source)), n => n.Next).ShouldBe(64);
    }

    [Fact]
    public void Derived_maps_inherit_explicit_MaxDepth()
    {
        var mapper = Mapper(c =>
        {
            c.CreateMap<BaseSource, BaseDestination>().MaxDepth(10).Include<DerivedSource, DerivedDestination>();
            c.CreateMap<DerivedSource, DerivedDestination>();
        });
        var source = DerivedChain();
        var destination = OnSmallStack(() => mapper.Map<BaseDestination>(source));
        destination.ShouldBeOfType<DerivedDestination>();
        Depth(destination, n => n.Next).ShouldBe(10);
    }

    [Fact]
    public void Derived_maps_get_default_MaxDepth()
    {
        var mapper = Mapper(c =>
        {
            c.CreateMap<BaseSource, BaseDestination>().Include<DerivedSource, DerivedDestination>();
            c.CreateMap<DerivedSource, DerivedDestination>();
        });
        var source = DerivedChain();
        Depth(OnSmallStack(() => mapper.Map<BaseDestination>(source)), n => n.Next).ShouldBe(64);
    }

    [Fact]
    public void Explicit_MaxDepth_on_derived_map_wins()
    {
        var mapper = Mapper(c =>
        {
            c.CreateMap<BaseSource, BaseDestination>().MaxDepth(10).Include<DerivedSource, DerivedDestination>();
            c.CreateMap<DerivedSource, DerivedDestination>().MaxDepth(3);
        });
        var source = DerivedChain();
        Depth(OnSmallStack(() => mapper.Map<BaseDestination>(source)), n => n.Next).ShouldBe(3);
    }

    [Fact]
    public void Recursive_ConstructUsing_fails_without_overflowing()
    {
        var mapper = Mapper(c => c.CreateMap<CtorNode, CtorNodeDto>()
            .ConstructUsing((source, context) => new CtorNodeDto(source.Next == null ? null : context.Mapper.Map<CtorNodeDto>(source.Next)))
            .ForAllMembers(o => o.Ignore()));
        var source = CtorChain();
        Should.Throw<InsufficientExecutionStackException>(() => OnSmallStack(() => mapper.Map<CtorNodeDto>(source)));
    }

    [Fact]
    public void Recursive_type_converter_fails_without_overflowing()
    {
        var mapper = Mapper(c => c.CreateMap<Node, NodeDto>()
            .ConvertUsing((source, _, context) => new NodeDto { Next = source.Next == null ? null : context.Mapper.Map<NodeDto>(source.Next) }));
        var source = Chain();
        Should.Throw<InsufficientExecutionStackException>(() => OnSmallStack(() => mapper.Map<NodeDto>(source)));
    }

    [Fact]
    public void Nested_dictionary_source_fails_without_overflowing()
    {
        var mapper = Mapper(_ => { });
        var source = new Dictionary<string, object>();
        var current = source;
        for (var i = 0; i < Levels; i++)
        {
            var child = new Dictionary<string, object>();
            current[nameof(Node.Next)] = child;
            current = child;
        }
        // Not wrapped: it reaches the caller in one unwind, not through a catch and rethrow per level of nesting.
        Should.Throw<InsufficientExecutionStackException>(() => OnSmallStack(() => mapper.Map<Node>(source)));
    }

    [Fact]
    public void Nested_dynamic_source_fails_without_overflowing()
    {
        var mapper = Mapper(_ => { });
        IDictionary<string, object> source = new System.Dynamic.ExpandoObject();
        var current = source;
        for (var i = 0; i < Levels; i++)
        {
            IDictionary<string, object> child = new System.Dynamic.ExpandoObject();
            current[nameof(Node.Next)] = child;
            current = child;
        }
        Should.Throw<InsufficientExecutionStackException>(() => OnSmallStack(() => mapper.Map<Node>((object)source)));
    }

    [Fact]
    public void Shallow_graphs_still_map_completely()
    {
        var mapper = Mapper(c =>
        {
            c.CreateMap<CtorNode, CtorNodeDto>();
            c.CreateMap<BaseSource, BaseDestination>().Include<DerivedSource, DerivedDestination>();
            c.CreateMap<DerivedSource, DerivedDestination>();
        });
        Depth(mapper.Map<CtorNodeDto>(new CtorNode(new CtorNode(new CtorNode(null)))), n => n.Next).ShouldBe(3);
        Depth(mapper.Map<BaseDestination>(new DerivedSource { Next = new DerivedSource { Next = new BaseSource() } }), n => n.Next).ShouldBe(3);
    }
}
