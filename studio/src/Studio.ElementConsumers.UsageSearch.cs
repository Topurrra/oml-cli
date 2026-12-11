using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>
    /// The results Find Usages would list for one object of a consumer, counted: each mention in an
    /// expression or other text, and each other property that points at it, once. A list of it or a
    /// field of an anonymous record isn't a usage itself: what uses those is.
    /// </summary>
    private sealed class UsageSearch(UsageApi usage, object source, object? owner)
    {
        private readonly HashSet<(object Owner, object Property, int Start, int Length)> found =
            new(new ResultComparer());

        public int Count => found.Count;

        public List<object> ReferersOf(object refered) => Reflect.Enumerate(usage.Referers.GetValue(refered));

        public void VisitReferers(object refered)
        {
            foreach (var referer in ReferersOf(refered))
            {
                Visit(referer, false, refered, 0);
            }
        }

        /// <param name="typedOnly">The referer has the refered as its type: an expression of that type doesn't
        /// count.</param>
        public void Visit(object referer, bool typedOnly, object refered, int depth)
        {
            if (depth > 8 || IsInsideOwner(referer)
                || usage.IsBeingUsed.Invoke(null, [source, referer, refered]) is not true)
            {
                return;
            }

            if (usage.AnonymousAttribute.IsInstanceOfType(referer))
            {
                foreach (var next in ReferersOf(referer))
                {
                    Visit(next, typedOnly, referer, depth + 1);
                }

                if (usage.AnonymousParent.GetValue(referer) is { } record)
                {
                    foreach (var next in ReferersOf(record))
                    {
                        Visit(next, typedOnly, record, depth + 1);
                    }
                }

                return;
            }

            if (usage.ListType.IsInstanceOfType(referer))
            {
                foreach (var next in ReferersOf(referer))
                {
                    Visit(next, typedOnly, referer, depth + 1);
                }

                return;
            }

            if (usage.PropertyObject.IsInstanceOfType(referer))
            {
                var property = usage.AsPropertyDescriptor.GetValue(usage.AssociatedProperty.GetValue(referer));
                var parent = usage.GetParent.Invoke(referer, null);
                if (typedOnly || property == null || parent == null
                    || !(Visible(property, parent) || IsArgumentParameter(parent, property)))
                {
                    return;
                }

                foreach (var location in Reflect.Enumerate(usage.Locations.Invoke(referer, [refered])))
                {
                    found.Add(
                        (
                            parent,
                            property,
                            Reflect.TryGet(location, "SelectionStart") as int? ?? -1,
                            Reflect.TryGet(location, "SelectionLength") as int? ?? -1));
                }

                return;
            }

            foreach (var listed in Reflect.Enumerate(usage.Properties.GetValue(referer)))
            {
                var property =
                    usage.TypeRecordDefinition.IsInstanceOfType(listed) ? usage.TypePropertyDescriptor.GetValue(listed)
                    ?? listed : listed;
                if ((Visible(property, referer) || IsArgumentParameter(referer, property))
                    && !Skipped(property, referer)
                    && ReferenceEquals(Value(property, referer), refered))
                {
                    found.Add((referer, listed, -1, -1));
                }
            }
        }

        private bool IsInsideOwner(object referer)
        {
            if (owner == null)
            {
                return false;
            }

            var current = referer;
            for (var level = 0; current != null && level < 12; level++, current = usage.GetParent.Invoke(current, null))
            {
                if (ReferenceEquals(current, owner))
                {
                    return true;
                }
            }

            return false;
        }

        private bool Visible(object property, object holder)
        {
            try
            {
                return usage.PropertyVisible.Invoke(property, [holder]) is true;
            }
            catch
            {
                // A property Service Studio cannot evaluate for this holder is not shown there.
                return false;
            }
        }

        private object? Value(object property, object holder)
        {
            try
            {
                return usage.PropertyValue.Invoke(property, [holder]);
            }
            catch
            {
                // A value Service Studio cannot evaluate for this holder counts as empty.
                return null;
            }
        }

        private bool IsArgumentParameter(object holder, object property) =>
            usage.Argument.IsInstanceOfType(holder) && ReferenceEquals(property, usage.ArgumentParameter);

        /// <summary>
        /// Properties Find Usages doesn't report: a link's target node, and an argument's parameter or
        /// an event filter's attribute unless that is what's searched and it has no value.
        /// </summary>
        private bool Skipped(object property, object holder)
        {
            if (ReferenceEquals(property, usage.LinkTarget))
            {
                return true;
            }

            if (ReferenceEquals(property, usage.ArgumentParameter))
            {
                return !(Reflect.TryGet(holder, "Parameter") is { } parameter && ReferenceEquals(parameter, source)
                    && Reflect.TryGet(holder, "Value") == null);
            }

            if (ReferenceEquals(property, usage.EventFilterAttribute))
            {
                return !(Reflect.TryGet(holder, "Attribute") is { } attribute && ReferenceEquals(attribute, source)
                    && Reflect.TryGet(holder, "Value") == null);
            }

            return false;
        }

        private sealed class ResultComparer : IEqualityComparer<(object Owner, object Property, int Start, int Length)>
        {
            public bool Equals(
                (object Owner, object Property, int Start, int Length) x,
                (object Owner, object Property, int Start, int Length) y) =>
                ReferenceEquals(x.Owner, y.Owner) && ReferenceEquals(x.Property, y.Property) && x.Start == y.Start
                    && x.Length == y.Length;

            public int GetHashCode((object Owner, object Property, int Start, int Length) r) =>
                HashCode.Combine(
                    System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(r.Owner),
                    System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(r.Property),
                    r.Start,
                    r.Length);
        }
    }
}
