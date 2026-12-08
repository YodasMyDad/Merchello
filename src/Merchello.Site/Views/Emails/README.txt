Merchello Email Template Overrides
==================================

Merchello ships 20 built-in responsive MJML email templates compiled inside the
Umbraco.Community.Merchello package under /App_Plugins/Merchello/Views/Emails/.

To customize any built-in email template for your site, place a matching .cshtml
file in this directory (/Views/Emails/<TemplateName>.cshtml). Host site files in
/Views/Emails/ automatically take precedence over the built-in templates and will
appear as "Site Override" in the Merchello backoffice Email editor.
