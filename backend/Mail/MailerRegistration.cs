namespace argus.Server.Mail;

internal static class MailerRegistration
{
    public static void AddAccountMailer(IServiceCollection services, string? devMailOutboxPath)
    {
#if DEBUG
        if (devMailOutboxPath is not null)
        {
            services.AddSingleton<IMailer, DevOutboxMailer>();

            return;
        }
#endif
        services.AddSingleton<IMailer, ResendMailer>();
    }
}
