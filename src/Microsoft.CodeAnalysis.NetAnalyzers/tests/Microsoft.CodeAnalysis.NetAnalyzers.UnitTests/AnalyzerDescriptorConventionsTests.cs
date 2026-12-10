// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.CodeAnalysis.NetAnalyzers.UnitTests
{
    [TestClass]
    public class AnalyzerDescriptorConventionsTests
    {
        private static readonly Regex s_caRuleIdRegex = new(@"^CA\d{4}$", RegexOptions.Compiled);

        [TestMethod]
        public void AllCaDescriptorsHaveMatchingHelpLinks()
        {
            Assembly[] analyzerAssemblies =
            [
                Assembly.Load("Microsoft.CodeAnalysis.NetAnalyzers"),
                Assembly.Load("Microsoft.CodeAnalysis.CSharp.NetAnalyzers"),
                Assembly.Load("Microsoft.CodeAnalysis.VisualBasic.NetAnalyzers"),
            ];

            List<string> violations = [];

            foreach (Assembly assembly in analyzerAssemblies)
            {
                foreach (Type type in assembly.GetTypes())
                {
                    if (type.IsAbstract || !typeof(DiagnosticAnalyzer).IsAssignableFrom(type))
                    {
                        continue;
                    }

                    if (Activator.CreateInstance(type) is not DiagnosticAnalyzer analyzer)
                    {
                        continue;
                    }

                    foreach (DiagnosticDescriptor descriptor in analyzer.SupportedDiagnostics)
                    {
                        if (!s_caRuleIdRegex.IsMatch(descriptor.Id))
                        {
                            continue;
                        }

                        string expectedHelpLink = $"https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/{descriptor.Id.ToLowerInvariant()}";
                        if (!string.Equals(descriptor.HelpLinkUri, expectedHelpLink, StringComparison.OrdinalIgnoreCase))
                        {
                            violations.Add($"{type.FullName} ({descriptor.Id}): expected HelpLinkUri '{expectedHelpLink}', found '{descriptor.HelpLinkUri}'");
                        }
                    }
                }
            }

            Assert.IsEmpty(
                violations,
                $"All CA diagnostic descriptors must be created via DiagnosticDescriptorHelper.Create with matching help links:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
        }
    }
}
