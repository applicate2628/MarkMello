namespace MarkMello.Presentation.ViewModels;

/// <summary>
/// The delimiter review sheet's state. Every transition between these is a discrete
/// user action or a discrete <c>PropertyChanged</c> event — there is no timer and no
/// polling anywhere in this surface.
/// <para>
/// There is deliberately no <c>Loading</c> member: the whole open/apply path is
/// synchronous (string analysis, string join, one property assignment), so a loading
/// state has no moment to occupy. Making any step of it asynchronous would REQUIRE
/// adding one.
/// </para>
/// <para>
/// There is deliberately no <c>Failed</c> or <c>PartiallyApplied</c> member either.
/// Nothing on this path performs I/O, and the write is ONE assignment of a
/// fully-computed string, so there is no moment at which some rows have landed and
/// others have not.
/// </para>
/// </summary>
public enum DocumentHealthReviewState
{
    /// <summary>No sheet. The document and its banner are as they were.</summary>
    Closed,

    /// <summary>Rows are listed and the reader is deciding.</summary>
    Reviewing,

    /// <summary>
    /// The buffer moved away from the pinned text, so the reviewed change no longer
    /// describes this document. Nothing was written; the reader may re-check or cancel.
    /// </summary>
    Stale,

    /// <summary>The scan found no reportable block to offer.</summary>
    Empty,
}
