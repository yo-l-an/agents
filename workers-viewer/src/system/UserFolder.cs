using System;

static class UserFolder
{
    public static readonly string Home = Environment.GetEnvironmentVariable("USERPROFILE");  // as the workers' own scripts read it
}
