using System.ComponentModel;
using p3ppc.dormdialogue.Template.Configuration;

namespace p3ppc.dormdialogue.Configuration
{
    public class Config : Configurable<Config>
    {
        [DisplayName("Debug Mode")]
        [Description("Logs which dorm members have new lines and why.")]
        [DefaultValue(false)]
        public bool DebugEnabled { get; set; } = false;
    }

    public class ConfiguratorMixin : ConfiguratorMixinBase
    {
    }
}
