using Jarvis.Service;

namespace Jarvis.Tests;

public class ReminderTextTests
{
    // Friday 18 December 2026, 15:10.
    static readonly DateTimeOffset Now = new(new DateTime(2026, 12, 18, 15, 10, 0), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 18)));

    [Theory]
    [InlineData("remind me tomorrow at 7 to call Riya", 19, 7)]
    [InlineData("kal mujhe at 5 yaad dilana chai", 19, 17)]
    [InlineData("remind me at 7 to call Riya", 18, 19)]
    [InlineData("remind me to buy 2 markers at 5pm", 18, 17)]
    public void Reminder_is_set_for_the_day_that_was_said(string said, int day, int hour)
    {
        var at = Assistant.When_(said, "note", Now)!.Value.At;
        Assert.Equal(day, at.Day); Assert.Equal(hour, at.Hour);
    }

    [Theory]
    [InlineData("en", "This was for")]
    [InlineData("hi", "के लिए था")]
    [InlineData("hinglish", "ke liye tha")]
    public void Late_reminder_says_so_in_every_language(string lang, string phrase) =>
        Assert.Contains(phrase, Reminders.Spoken(new("r1", Now.AddHours(-1), "chai", "note", lang), Now));
}
