namespace OmlCli;

// Internal feature switches. Fixed in the build: no setting, environment variable or option turns one on.
static class Features
{
    // The platform server and LifeTime commands (ServerApi, ServerCheck, LifeTime). Off: no command, option or setting reaches them.
    public static bool PlatformServer => false;
}
