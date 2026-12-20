// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System.Reflection;
using System.Runtime.Versioning;

[assembly: AssemblyTitle("Immich Drive")]
[assembly: AssemblyProduct("Immich Drive")]
[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyFileVersion("1.3.0.0")]
// Sans cet attribut, .NET Framework retombe sur ses anciens réglages (TLS 1.0, chemins limités à 260 caractères).
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
