using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Models;

/// <summary>One query of a <c>SearchBatch</c> call: the text, how many hits, and an optional scope.</summary>
public sealed record BatchQuery(string Query, int Top = 10, SearchScope? Scope = null);
