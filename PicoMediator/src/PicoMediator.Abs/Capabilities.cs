namespace PicoMediator.Abs;

/// <summary>
/// Declares that the marked type (or every type in the assembly) needs mediator code
/// generation, and — through the subclasses of this attribute — <b>which</b> capabilities.
/// </summary>
/// <remarks>
/// <para>
/// <b>This attribute is optional, and not marking anything is the full-capability default.</b>
/// A type is discovered by shape alone today: an <see cref="INotification"/> implementation
/// with a base type gets a base-typed publish bridge whether or not anything publishes it as
/// that base. That is the right default — a base-typed publish can come from an assembly this
/// compilation cannot see, so the generator cannot infer it — but it is not free: on a
/// 1,425-event application the bridges were 376,688 bytes of the AOT image.
/// </para>
/// <para>
/// <b>The parent attribute means all capabilities (today's behaviour). A subclass means only
/// the one capability it names.</b> So:
/// </para>
/// <code>
/// [PicoMediatorGenerated]                  // everything: handlers, dispatch, event bridges
/// public interface IDomainEvent : IEvent { }
///
/// [PicoMediatorHandlerOnly]                // handlers + dispatch, no base-typed bridge
/// public record OrderPlaced(int Id) : IEvent { }
/// </code>
/// <para>
/// <b>Do not mark a type <see cref="PicoMediatorHandlerOnly"/> if anything can publish it as a
/// base type.</b> The bridge is what makes a base-typed publish reach concrete subscribers;
/// removing it is a silently dropped event, not a build error — the compiler cannot tell
/// <c>Publish&lt;IEvent&gt;(x)</c> was meant for a type that opted out. This is the reason the
/// attribute is an explicit opt-out and not an inferred one.
/// </para>
/// </remarks>
[AttributeUsage(
    AttributeTargets.Class
        | AttributeTargets.Struct
        | AttributeTargets.Interface
        | AttributeTargets.Assembly,
    AllowMultiple = false,
    Inherited = false
)]
public class PicoMediatorGeneratedAttribute : Attribute { }

/// <summary>
/// Capability subset: generate the handler side only (handler dispatch switch and handler
/// registration) and <b>no base-typed publish bridge</b> for this type.
/// </summary>
/// <remarks>
/// Use only where nothing publishes the type through a base interface or base class — see the
/// warning on <see cref="PicoMediatorGeneratedAttribute"/>. A base-typed publish of an opted-out
/// type reaches nobody, with no diagnostic.
/// </remarks>
[AttributeUsage(
    AttributeTargets.Class
        | AttributeTargets.Struct
        | AttributeTargets.Interface
        | AttributeTargets.Assembly,
    AllowMultiple = false,
    Inherited = false
)]
public sealed class PicoMediatorHandlerOnlyAttribute : PicoMediatorGeneratedAttribute { }
