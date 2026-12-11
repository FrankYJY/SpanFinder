using Span.Helpers;

namespace Span.Services;

/// <summary>
/// Pure helpers for the Miller view's explicit RootPath. Kept free of WinUI so
/// the containment/parent rules can be unit-tested.
/// </summary>
public static class MillerRootHelper
{
    public static string NormalizeRemoteDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var normalized = path.Replace('\\', '/');
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        return normalized.Length > 1 ? normalized.TrimEnd('/') : "/";
    }

    public static bool IsRemotePathWithin(string target, string root)
    {
        try
        {
            if (!FileSystemRouter.IsRemotePath(target) ||
                !FileSystemRouter.IsRemotePath(root))
                return false;

            if (!string.Equals(
                    FileSystemRouter.GetUriPrefix(target),
                    FileSystemRouter.GetUriPrefix(root),
                    StringComparison.OrdinalIgnoreCase))
                return false;

            var targetPath = NormalizeRemoteDir(FileSystemRouter.ExtractRemotePath(target));
            var rootPath = NormalizeRemoteDir(FileSystemRouter.ExtractRemotePath(root));
            if (rootPath == "/") return true;
            return string.Equals(targetPath, rootPath, StringComparison.Ordinal) ||
                   targetPath.StartsWith(rootPath + "/", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsLocalPathWithin(string path, string root)
    {
        try
        {
            if (FileSystemRouter.IsRemotePath(path) ||
                FileSystemRouter.IsRemotePath(root) ||
                ArchivePathHelper.IsArchivePath(path) ||
                ArchivePathHelper.IsArchivePath(root))
                return false;

            var fullPath = System.IO.Path.GetFullPath(path);
            var fullRoot = System.IO.Path.GetFullPath(root);
            if (string.Equals(fullPath, fullRoot, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!fullRoot.EndsWith(System.IO.Path.DirectorySeparatorChar))
                fullRoot += System.IO.Path.DirectorySeparatorChar;

            return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool PathsEqual(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;

        if (FileSystemRouter.IsRemotePath(a) && FileSystemRouter.IsRemotePath(b))
        {
            return string.Equals(
                       FileSystemRouter.GetUriPrefix(a),
                       FileSystemRouter.GetUriPrefix(b),
                       StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(
                       NormalizeRemoteDir(FileSystemRouter.ExtractRemotePath(a)),
                       NormalizeRemoteDir(FileSystemRouter.ExtractRemotePath(b)),
                       StringComparison.Ordinal);
        }

        return string.Equals(
            a.TrimEnd('\\', '/'),
            b.TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);
    }

    public static string? GetParentPath(string path)
    {
        if (ArchivePathHelper.IsArchivePath(path))
            return null;

        if (FileSystemRouter.IsRemotePath(path))
        {
            var prefix = FileSystemRouter.GetUriPrefix(path);
            var remote = NormalizeRemoteDir(FileSystemRouter.ExtractRemotePath(path));
            if (remote == "/") return null;

            int slash = remote.LastIndexOf('/');
            var parentRemote = slash <= 0 ? "/" : remote[..slash];
            return prefix + parentRemote;
        }

        try
        {
            var trimmed = path.TrimEnd('\\', '/');
            if (string.IsNullOrEmpty(trimmed)) return null;

            // Drive root (D:\, C:\) has no parent above it.
            if (trimmed.Length == 2 && trimmed[1] == ':') return null;

            var parent = System.IO.Directory.GetParent(trimmed);
            return parent?.FullName;
        }
        catch
        {
            return null;
        }
    }
}
