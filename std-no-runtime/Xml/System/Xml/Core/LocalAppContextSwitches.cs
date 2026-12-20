// Ported from dotnet/runtime v10.0.16,
//   src/libraries/System.Private.Xml/src/System/Xml/Core/LocalAppContextSwitches.cs (MIT).
// SharpOS cut: every switch but DisableOptimizedXmlTextReaderAttributeBufferInvalidation —
// the others belong to parts not ported (serialization, schemas, XSLT, the URL
// resolver); see README.md beside the port.
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using SwitchesHelpers = System.LocalAppContextSwitches;

namespace System.Xml
{
    internal static class LocalAppContextSwitches
    {
        private static int s_disableOptimizedXmlTextReaderAttributeBufferInvalidation;
        public static bool DisableOptimizedXmlTextReaderAttributeBufferInvalidation
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                return SwitchesHelpers.GetCachedSwitchValue(
                    "Switch.System.Xml.DisableOptimizedXmlTextReaderAttributeBufferInvalidation",
                    ref s_disableOptimizedXmlTextReaderAttributeBufferInvalidation);
            }
        }
    }
}
