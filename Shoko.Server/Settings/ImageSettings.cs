using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Shoko.Abstractions.UI.Attributes;
using Shoko.Abstractions.UI.Enums;

namespace Shoko.Server.Settings;

public class ImageSettings
{
    /// <summary>
    ///   List of user-registered image template URLs.
    /// </summary>
    [List(ListType = DisplayListType.ComplexInline)]
    public List<ImageTemplateUrlConfiguration> ImageTemplateUrls { get; set; } = [];
}
