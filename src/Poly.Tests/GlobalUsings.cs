global using Poly.AbstractSyntax.Analysis;
global using Poly.AbstractSyntax;
global using Poly.AbstractSyntax.Nodes;
global using Poly.Interpretation.Analysis;
global using Poly.Extensions.CSharp;
global using Poly.Runtime;
global using Poly.Tests.TestHelpers;
global using ProductCatalog = Poly.Extensions.Product.ProductCatalog;

global using TUnit.Assertions;
global using TUnit.Assertions.Extensions;
global using TUnit.Core;

global using static Poly.AbstractSyntax.NodeExtensions;
// Resolve same ambiguity as the Poly project (Expression = LINQ, not AST)
global using Expression = System.Linq.Expressions.Expression;