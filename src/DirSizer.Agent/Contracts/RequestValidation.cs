namespace DirSizer.Agent;

internal static class RequestValidation
{
    internal static bool TryNormalize(Request request, out Request normalized)
    {
        normalized = request;
        if (request.Limit is < 1 or > Request.MaxLimit || request.Depth is < 1 or > Request.MaxDepth)
            return false;

        string under = request.Under.Replace('\\', '/');
        if (under != ".")
        {
            foreach (string part in under.Split('/'))
            {
                if (part is "" or "." or ".." || part.Contains(':') || part[^1] is ' ' or '.')
                    return false;
            }
        }

        if (request.Op == "find")
        {
            if (request.Name is null)
                return false;

            try
            {
                _ = new FileFilter(request.Name, request.PathFilter);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        normalized = request with { Under = under };
        return true;
    }
}
