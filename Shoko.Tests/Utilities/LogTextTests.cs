using Shoko.Server.Utilities;
using Xunit;

namespace Shoko.Tests.Utilities;

public class LogTextTests
{
    [Fact]
    public void ForLog_ReplacesLineBreaksAndControlCharacters()
        => Assert.Equal("admin_[2026-12-07] [W] fake_", LogText.ForLog("admin\n[2026-12-07] [W] fake\r"));
}
