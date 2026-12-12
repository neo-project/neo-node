// Copyright (C) 2015-2026 The Neo Project.
//
// EnumerationPage.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

namespace Neo.Plugins.RestServer.Helpers;

internal static class EnumerationPage
{
    public static int GetOffset(int page, int size, int? maxPageSize = null)
    {
        var settings = RestServerSettings.Current;
        var end = ((long)page - 1) * size + size;
        if (page < 1 || size < 1 || size > settings.MaxPageSize || size > (maxPageSize ?? int.MaxValue) || end > settings.MaxEnumerationItems)
            throw new Exceptions.InvalidParameterRangeException();

        return (int)(end - size);
    }
}
