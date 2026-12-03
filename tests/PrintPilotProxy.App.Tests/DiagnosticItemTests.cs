using System.Collections.Generic;
using FluentAssertions;
using PrintPilotProxy.App.Localization;
using PrintPilotProxy.App.ViewModels;
using Xunit;

namespace PrintPilotProxy.App.Tests;

public class DiagnosticItemTests
{
    [Fact]
    public void StatusLabel_UsesReadableLocalizedTextAndNotifiesOnStateChange()
    {
        var item = new DiagnosticItem();
        var changed = new List<string?>();
        item.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        item.IsRunning = true;
        item.StatusLabel.Should().Be("...");
        changed.Should().Contain(nameof(DiagnosticItem.StatusLabel));

        changed.Clear();
        item.IsRunning = false;
        item.Passed = true;
        item.StatusLabel.Should().Be(LocalizationService.Instance["Common.OK"]);
        item.StatusLabel.Should().NotContain("\uE73E");
        changed.Should().Contain(nameof(DiagnosticItem.StatusLabel));

        item.Passed = false;
        item.StatusLabel.Should().Be(LocalizationService.Instance["Common.Error"]);
        item.StatusLabel.Should().NotContain("\uE7BA");
    }
}
