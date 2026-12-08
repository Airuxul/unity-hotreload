using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Air.HotReload.Server;

/// <summary>
/// 让补丁 pdb 的序列点和原文件一致（起止的行和列），原文件里下的断点能命中补丁方法。
/// 改写时给会生成序列点的语法标上它在原文件里的序列点范围（Mark），给来自源码的记号标上原位置（Keep）。
/// 出补丁源码时（Apply）每个序列点起点另起一行，前面写 #line (起行,起列)-(止行,止列) 偏移 "原文件"：
/// 序列点恰好从偏移列开始时，Roslyn 直接用这个范围，和补丁里这段代码改写后多长无关。
/// 其余记号尽量放回原行原列（没标到的序列点也能落在对的位置）；签名、胶水代码 #line hidden。
/// 范围 #line（C# 10 加的写法）Roslyn 不按语言版本拦，补丁照样按 C# 9 编译。
/// 只改记号之间的空白，不动记号本身；插值字符串整体原样输出（里面加空白会改字符串，C# 9 的插值里也不能换行）。
/// </summary>
static class LineDirectives
{
    const string Point = "AirHR.Point";
    const string Origin = "AirHR.Origin";
    const string Sha256Guid = "{8829d00f-11b8-4213-878b-770e8597ac16}";

    /// <summary>original 处有序列点：范围按编译器的规则从 original 算，起点是 node 的第一个记号。</summary>
    public static T Mark<T>(T node, SyntaxNode original) where T : SyntaxNode
    {
        return original == null ? node : Mark(node, original.SyntaxTree, SpanOf(original));
    }

    /// <summary>范围已知（字段初始值、构造函数链调用等）。</summary>
    public static T Mark<T>(T node, SyntaxTree tree, TextSpan span) where T : SyntaxNode
    {
        return Data(tree, span) is { } data ? node.WithAdditionalAnnotations(new SyntaxAnnotation(Point, data)) : node;
    }

    /// <summary>序列点起点是单个记号（块的大括号、foreach 的 in 等）；end 是范围终点，默认就是这个记号。</summary>
    public static SyntaxToken Mark(SyntaxToken token, SyntaxToken original, int? end = null)
    {
        var span = TextSpan.FromBounds(original.SpanStart, end ?? original.Span.End);
        return Data(original.SyntaxTree, span) is { } data ? token.WithAdditionalAnnotations(new SyntaxAnnotation(Point, data)) : token;
    }

    /// <summary>来自源码的记号：放得下就放回原位置。</summary>
    public static SyntaxToken Keep(SyntaxToken token, SyntaxToken original)
    {
        return Data(original.SyntaxTree, original.Span) is { } data ? token.WithAdditionalAnnotations(new SyntaxAnnotation(Origin, data)) : token;
    }

    /// <summary>
    /// 编译器给这类语法生成的序列点范围（Roslyn 的规则）：复合语句只到头部，里面的语句各有自己的点；
    /// 局部变量声明不含 using 等前缀，有多个变量时第一个点只到第一个变量。
    /// </summary>
    public static TextSpan SpanOf(SyntaxNode n)
    {
        return n switch
        {
            IfStatementSyntax s => Head(s, s.CloseParenToken),
            WhileStatementSyntax s => Head(s, s.CloseParenToken),
            SwitchStatementSyntax s => Head(s, s.CloseParenToken.IsMissing ? s.Expression.GetLastToken() : s.CloseParenToken),
            LockStatementSyntax s => Head(s, s.CloseParenToken),
            UsingStatementSyntax s => Head(s, s.CloseParenToken),
            FixedStatementSyntax s => Head(s, s.CloseParenToken),
            CommonForEachStatementSyntax s => s.ForEachKeyword.Span,
            CatchClauseSyntax s => s.Declaration != null ? TextSpan.FromBounds(s.SpanStart, s.Declaration.Span.End) : s.CatchKeyword.Span,
            DoStatementSyntax or ForStatementSyntax or BlockSyntax or TryStatementSyntax or CheckedStatementSyntax or UnsafeStatementSyntax
                or LabeledStatementSyntax or LocalFunctionStatementSyntax => n.GetFirstToken().Span,
            LocalDeclarationStatementSyntax s => TextSpan.FromBounds(s.Declaration.SpanStart, s.Declaration.Variables.Count == 1 ? s.Span.End : s.Declaration.Variables[0].Span.End),
            VariableDeclarationSyntax d => TextSpan.FromBounds(d.SpanStart, d.Variables[0].Span.End),
            // foreach 的迭代变量（in 后面的集合表达式也可能是 TypeSyntax，比如一个标识符）
            TypeSyntax t when t.Parent is ForEachStatementSyntax f && f.Type == t => TextSpan.FromBounds(t.SpanStart, f.Identifier.Span.End),
            _ => n.Span,
        };
    }

    static TextSpan Head(SyntaxNode statement, SyntaxToken last) => TextSpan.FromBounds(statement.SpanStart, last.Span.End);

    // 解析出来的辅助节点（ParseExpression 等）不在源文件里，不标
    static string Data(SyntaxTree tree, TextSpan span)
    {
        if (string.IsNullOrEmpty(tree?.FilePath) || span.Length == 0) return null;
        var s = tree.GetLineSpan(span);
        return $"{s.StartLinePosition.Line + 1}|{s.StartLinePosition.Character}|{s.EndLinePosition.Line + 1}|{s.EndLinePosition.Character}|{tree.FilePath}";
    }

    /// <summary>原文件里的一段：行从 1 起，列从 0 起，终点不含。</summary>
    readonly record struct Place(int Line, int Column, int EndLine, int EndColumn, string Path);

    static Place? Read(SyntaxAnnotation a)
    {
        if (a?.Data == null) return null;
        var parts = a.Data.Split('|', 5);
        return new Place(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]), parts[4]);
    }

    /// <summary>规范化后的补丁源码 → 插好 #line / #pragma checksum 的文本。</summary>
    /// <param name="source">按路径取原文件文本（照抄缩进用），取不到返回 null</param>
    public static string Apply(SyntaxNode root, Func<string, SourceText> source)
    {
        var full = root.ToFullString();
        var eol = full.Contains("\r\n") ? "\r\n" : "\n";
        var points = root.GetAnnotatedNodesAndTokens(Point).ToList();
        // 没有来自源码的代码（支持类等）：整个文件 hidden，单步时直接穿过
        if (points.Count == 0) return "#line hidden" + eol + full;

        var w = new Writer(eol, source);
        foreach (var path in points.Select(a => Read(a.GetAnnotations(Point).First())?.Path).Where(p => p != null).Distinct())
        {
            if (Checksum(path) is { } hash) w.Raw($"#pragma checksum \"{path}\" \"{Sha256Guid}\" \"{hash}\"" + eol);
        }

        SyntaxToken previous = default;
        var skipUntil = -1;
        foreach (var token in root.DescendantTokens())
        {
            if (token.SpanStart < skipUntil) continue;
            var glued = previous != default && previous.TrailingTrivia.Count == 0 && token.LeadingTrivia.Count == 0;
            var last = token;
            var text = token.Text;
            if (Atomic(token) is { } atomic)
            {
                text = atomic.ToString();
                last = atomic.GetLastToken();
                skipUntil = atomic.Span.End;
            }

            if (token.IsKind(SyntaxKind.EndOfFileToken)) w.Hidden(token.LeadingTrivia.ToFullString(), "", "", glued: false);
            else if (InRegion(token)) w.Mapped(text, PointOf(token), Read(token.GetAnnotations(Origin).FirstOrDefault()), glued);
            else w.Hidden(token.LeadingTrivia.ToFullString(), text, last.TrailingTrivia.ToFullString(), glued);
            previous = last;
        }
        return w.ToString();
    }

    // 最外层插值字符串的第一个记号：整个插值字符串当一个整体输出
    static SyntaxNode Atomic(SyntaxToken token)
    {
        SyntaxNode outer = null;
        for (var n = token.Parent; n != null; n = n.Parent)
        {
            if (n is InterpolatedStringExpressionSyntax) outer = n;
        }
        return outer != null && outer.GetFirstToken() == token ? outer : null;
    }

    static bool InRegion(SyntaxToken token)
    {
        if (token.HasAnnotations(Point)) return true;
        for (var n = token.Parent; n != null; n = n.Parent)
        {
            if (n.HasAnnotations(Point)) return true;
        }
        return false;
    }

    // 记号自己是起点，或者是某个起点节点的第一个记号；几个起点在同一个记号上时取记号自己的，再取最里层的
    static Place? PointOf(SyntaxToken token)
    {
        if (token.HasAnnotations(Point)) return Read(token.GetAnnotations(Point).First());
        for (var n = token.Parent; n != null && n.SpanStart == token.SpanStart; n = n.Parent)
        {
            if (n.HasAnnotations(Point)) return Read(n.GetAnnotations(Point).First());
        }
        return null;
    }

    static string Checksum(string path)
    {
        try
        {
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    sealed class Writer
    {
        readonly StringBuilder _sb = new();
        readonly string _eol;
        readonly Func<string, SourceText> _source;
        readonly Dictionary<string, SourceText> _texts = new();
        string _path = "";      // 当前输出行映射到的原文件；null 是 #line hidden，"" 是文件开头（还没有任何 #line）
        int _line;              // 当前输出行对应的原行号
        int _column;            // 当前输出行已写的字符数
        bool _lineStart = true; // 当前输出行只有空白

        public Writer(string eol, Func<string, SourceText> source)
        {
            _eol = eol;
            _source = source;
        }

        bool Mapping => !string.IsNullOrEmpty(_path);

        public override string ToString()
        {
            if (!_lineStart) NewLine();
            return _sb.ToString();
        }

        public void Raw(string text) => Write(text);

        void Write(string text)
        {
            _sb.Append(text);
            var last = text.LastIndexOf('\n');
            if (last < 0)
            {
                _column += text.Length;
                _lineStart &= text.Trim().Length == 0;
                return;
            }
            if (Mapping) _line += text.Count(c => c == '\n');
            _column = text.Length - last - 1;
            _lineStart = text.Substring(last + 1).Trim().Length == 0;
        }

        void NewLine() => Write(_eol);

        void Pad(int n)
        {
            if (n > 0) Write(new string(' ', n));
        }

        void Directive(string text)
        {
            if (!_lineStart) NewLine();
            _sb.Append(text).Append(_eol);
            _column = 0;
            _lineStart = true;
        }

        /// <summary>不需要映射的代码：按规范化排版原样输出。</summary>
        public void Hidden(string leading, string text, string trailing, bool glued)
        {
            // 紧贴在映射代码后面的记号（表达式体后的 ; 等）留在同一行
            if (glued && Mapping && !_lineStart)
            {
                Write(text);
                return;
            }
            if (_path != null)
            {
                Directive("#line hidden");
                _path = null;
            }
            if (_lineStart) leading = leading.TrimStart('\r', '\n');
            Write(leading + text + trailing);
        }

        /// <param name="point">序列点：另起一行，用范围 #line 指到原文件里的这段</param>
        /// <param name="origin">来自源码的记号的原位置：同一行放得下就补空格，在更靠下的行就换行过去</param>
        /// <param name="glued">规范化排版里和前一个记号紧贴（a.b、f(x) 等），否则至少隔一个空格</param>
        public void Mapped(string text, Place? point, Place? origin, bool glued)
        {
            if (point is { } p)
            {
                StartPoint(p);
                Write(text);
                return;
            }
            var min = glued || _lineStart ? 0 : 1;
            // 只往后放：改写可能调换记号顺序（o.M(a) → X.M(o, a)），往回放会把行号弄乱
            if (origin is { } o && Mapping && _path == o.Path && o.Line >= _line)
            {
                if (o.Line == _line && o.Column - _column >= min)
                {
                    if (_column == 0) Write(IndentOf(o));
                    else Pad(o.Column - _column);
                    Write(text);
                    return;
                }
                if (o.Line > _line)
                {
                    if (!_lineStart) NewLine();
                    while (_line < o.Line) NewLine();
                    Write(IndentOf(o));
                    Write(text);
                    return;
                }
            }
            Pad(min);
            Write(text);
        }

        // 序列点从偏移列（从 1 起）开始时用整个范围；范围的止列是最后一个字符（从 1 起），等于从 0 起的不含终点
        void StartPoint(Place p)
        {
            var indent = IndentOf(p);
            Directive($"#line ({p.Line},{p.Column + 1})-({p.EndLine},{p.EndColumn}) {indent.Length + 1} \"{p.Path}\"");
            _path = p.Path;
            _line = p.Line;
            Write(indent);
        }

        // 照抄原文件这一行的缩进（制表符也一样），后面的记号放回原列时列号逐字符对上；不是纯缩进时补空格
        string IndentOf(Place p)
        {
            if (Text(p.Path) is { } text && p.Line - 1 < text.Lines.Count)
            {
                var line = text.Lines[p.Line - 1];
                if (line.Start + p.Column <= line.End)
                {
                    var prefix = text.ToString(new TextSpan(line.Start, p.Column));
                    if (prefix.Trim().Length == 0) return prefix;
                }
            }
            return new string(' ', p.Column);
        }

        SourceText Text(string path)
        {
            if (!_texts.TryGetValue(path, out var text)) _texts[path] = text = _source?.Invoke(path);
            return text;
        }
    }
}
