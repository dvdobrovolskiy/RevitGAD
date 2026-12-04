// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;

namespace RevitGAD;

internal sealed class ProjectState
{
    // Access only from Revit callbacks. A reopened document gets a fresh write token.
    private static readonly List<ProjectState> Open = new();
    private readonly Document document;
    private readonly string session = Guid.NewGuid().ToString("N");
    private long revision;
    private ProjectState(Document doc) { document = doc; }
    public string Token => session + "-" + revision;
    public static ProjectState For(Document doc)
    {
        Open.RemoveAll(p => !p.document.IsValidObject);
        var state = Open.FirstOrDefault(p => p.document.Equals(doc));
        if (state != null) return state;
        state = new ProjectState(doc);
        Open.Add(state);
        return state;
    }
    public static void Changed(Document doc) => For(doc).revision++;
    public string StorageKey
    {
        get
        {
            if (string.IsNullOrEmpty(document.PathName)) return session;
            string source = document.CreationGUID + "|" + document.PathName.ToUpperInvariant();
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();
        }
    }
}
