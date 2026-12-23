namespace Pigeon.Desktop.Rendering.Tests;

/// <summary>
/// Переход масштаба обязан завершаться точно в цели (M1.4): если из-за округления IEEE-754
/// значение никогда не сравняется с целью, <see cref="ScaleTransition.IsAnimating"/> залипает
/// в true и хост крутится вечно вместо покоя (ТЗ §37).
/// </summary>
public sealed class ScaleTransitionTests
{
    private const double BaseSize = 0.62;

    [Fact]
    public void Value_AfterMovingFrom300To100Percent_EqualsTargetExactly()
    {
        var transition = new ScaleTransition(TimeSpan.FromMilliseconds(350));
        transition.SetTarget(BaseSize * 3.0, TimeSpan.Zero);
        transition.SetTarget(BaseSize * 1.0, TimeSpan.FromSeconds(1));

        var value = transition.Value(TimeSpan.FromHours(1));

        Assert.Equal(BaseSize * 1.0, value);
    }

    [Fact]
    public void Value_AfterMovingFrom300To125Percent_EqualsTargetExactly()
    {
        var transition = new ScaleTransition(TimeSpan.FromMilliseconds(350));
        transition.SetTarget(BaseSize * 3.0, TimeSpan.Zero);
        transition.SetTarget(BaseSize * 1.25, TimeSpan.FromSeconds(1));

        var value = transition.Value(TimeSpan.FromHours(1));

        Assert.Equal(BaseSize * 1.25, value);
    }

    [Fact]
    public void IsAnimating_AfterTransitionElapsed_ReturnsFalse()
    {
        var transition = new ScaleTransition(TimeSpan.FromMilliseconds(350));
        transition.SetTarget(BaseSize * 3.0, TimeSpan.Zero);
        transition.SetTarget(BaseSize * 1.0, TimeSpan.FromSeconds(1));

        Assert.False(transition.IsAnimating(TimeSpan.FromHours(1)));
    }

    [Fact]
    public void IsAnimating_DuringRetargetedTransition_AnimatesAndLandsExactly()
    {
        var transition = new ScaleTransition(TimeSpan.FromMilliseconds(350));
        transition.SetTarget(BaseSize * 3.0, TimeSpan.Zero);
        transition.SetTarget(BaseSize * 1.0, TimeSpan.FromSeconds(1));
        var retargetAt = TimeSpan.FromSeconds(1) + TimeSpan.FromMilliseconds(175);
        transition.SetTarget(BaseSize * 1.25, retargetAt);

        Assert.True(transition.IsAnimating(retargetAt));
        Assert.False(transition.IsAnimating(retargetAt + TimeSpan.FromMilliseconds(350)));
        Assert.Equal(BaseSize * 1.25, transition.Value(retargetAt + TimeSpan.FromMilliseconds(350)));
    }

    [Fact]
    public void IsAnimating_WithZeroDuration_IsFalse_AndValueEqualsTarget()
    {
        var transition = new ScaleTransition(TimeSpan.Zero);
        transition.SetTarget(BaseSize * 3.0, TimeSpan.Zero);
        transition.SetTarget(BaseSize * 1.0, TimeSpan.FromSeconds(1));

        Assert.False(transition.IsAnimating(TimeSpan.FromSeconds(1)));
        Assert.Equal(BaseSize * 1.0, transition.Value(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void IsAnimating_AfterFirstValue_IsFalse()
    {
        var transition = new ScaleTransition(TimeSpan.FromMilliseconds(350));
        transition.SetTarget(BaseSize * 1.5, TimeSpan.FromMinutes(2));

        Assert.False(transition.IsAnimating(TimeSpan.FromMinutes(2)));
        Assert.False(transition.IsAnimating(TimeSpan.FromMinutes(2) + TimeSpan.FromMilliseconds(100)));
    }
}
