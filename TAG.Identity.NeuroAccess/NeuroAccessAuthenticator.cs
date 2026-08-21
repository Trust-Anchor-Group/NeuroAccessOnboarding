using Paiwise;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Waher.Content;
using Waher.Events;
using Waher.IoTGateway;
using Waher.Persistence;
using Waher.Persistence.Filters;
using Waher.Persistence.Serialization;
using Waher.Runtime.Inventory;
using Waher.Runtime.Settings;
using Waher.Script;

namespace TAG.Identity.NeuroAccess
{
	/// <summary>
	/// Service that authenticates Neuro-Access digital identity applications.
	/// </summary>
	public class NeuroAccessAuthenticator : IIdentityAuthenticatorService, IModule
	{
		/// <summary>
		/// Prefix for settings keys
		/// </summary>
		public static readonly string Prefix = typeof(NeuroAccessAuthenticator).Namespace;

		/// <summary>
		/// Key for Onboarding neuron setting parameter.
		/// </summary>
		public static readonly string OnboardingNeuronKey = "Onboarding.DomainName";

		/// <summary>
		/// Onboarding Neuron host.
		/// </summary>
		private static string onboardingNeuron = null;

		/// <summary>
		/// Service that authenticates Neuro-Access digital identity applications.
		/// </summary>
		public NeuroAccessAuthenticator()
		{
		}

		#region IModule

		/// <summary>
		/// Is called when the module is being started.
		/// </summary>
		public Task Start()
		{
			return InvalidateCurrent();
		}

		/// <summary>
		/// Is called when the module is being stopped.
		/// </summary>
		public Task Stop()
		{
			onboardingNeuron = null;
			return Task.CompletedTask;
		}

		#endregion

		#region IIdentityAuthenticatorService


		/// <summary>
		/// ID of service provider.
		/// </summary>
		public string Id => typeof(NeuroAccessAuthenticator).Namespace;

		/// <summary>
		/// Displayable name of service provider.
		/// </summary>
		public string Name => "Neuro-Access Identity Authenticator";

		/// <summary>
		/// Optional URL to icon of service provider.
		/// </summary>
		public string IconUrl => string.Empty;

		/// <summary>
		/// Width of icon, if available.
		/// </summary>
		public int IconWidth => 0;

		/// <summary>
		/// Height of icon, if available.
		/// </summary>
		public int IconHeight => 0;

		/// <summary>
		/// Required properties for the identity authenticator service.
		/// </summary>
		public string[] RequiredProperties => new string[]
		{
			PersonalInformation.JidTag,
			PersonalInformation.CountryTag
		};

		/// <summary>
		/// Optional properties for the identity authenticator service.
		/// </summary>
		public string[] OptionalProperties => new string[]
		{
			PersonalInformation.EMailTag,
			PersonalInformation.PhoneTag
		};

		/// <summary>
		/// Required attachments for the identity authenticator service.
		/// </summary>
		public string[] RequiredAttachments => Array.Empty<string>();

		/// <summary>
		/// Optional attachments for the identity authenticator service.
		/// </summary>
		public string[] OptionalAttachments => Array.Empty<string>();

		/// <summary>
		/// Loads service configuration.
		/// </summary>
		public static async Task InvalidateCurrent()
		{
			onboardingNeuron = await RuntimeSettings.GetAsync(OnboardingNeuronKey, "id.tagroot.io");
		}

		/// <summary>
		/// Checks if the service supports the authentication of an identity application.
		/// </summary>
		/// <param name="Application">Identity application</param>
		/// <returns>How well the application is handled by the service.</returns>
		public Grade Supports(IIdentityApplication Application)
		{
			if (string.IsNullOrWhiteSpace(onboardingNeuron))
				return Grade.NotAtAll;

			bool HasEMail = !string.IsNullOrEmpty(Application.PersonalInformation.EMail);
			bool HasPhoneNr = !string.IsNullOrEmpty(Application.PersonalInformation.Phone);
			bool HasJid = !string.IsNullOrEmpty(Application.PersonalInformation.Jid);
			bool HasCountry = !string.IsNullOrEmpty(Application.PersonalInformation.Country);

			if ((HasEMail || HasPhoneNr) && HasJid && HasCountry)
				return Grade.Perfect;
			else
				return Grade.NotAtAll;
		}

		/// <summary>
		/// Validates an identity application.
		/// </summary>
		/// <param name="Application">Identity application.</param>
		public async Task Validate(IIdentityApplication Application)
		{
			if (string.IsNullOrEmpty(onboardingNeuron))
			{
				Application.ReportError("Service not configured correctly. Please contact operator.",
					"en", "ServiceNotConfigured", ValidationErrorType.Service, this);
				return;
			}

			string Jid = Application.PersonalInformation.Jid;
			int i = Jid.IndexOf('@');
			if (i < 0)
			{
				Application.ReportError("Invalid JID.", "en", "InvalidJid", ValidationErrorType.Client, this);
				return;
			}

			string Domain = Jid[(i + 1)..];
			if (!Gateway.IsDomain(Domain, true))
			{
				Application.ReportError("Invalid JID.", "en", "InvalidJid", ValidationErrorType.Client, this);
				return;
			}

			string AccountName = Jid[..i];
			GenericObject LastLogin = null;

			foreach (GenericObject Obj in await Database.Find<GenericObject>("BrokerAccountLogins", 0, 1, new FilterFieldEqualTo("UserName", AccountName)))
			{
				LastLogin = Obj;
				break;
			}

			if (LastLogin is null)
			{
				Application.ReportError("No login registered on Neuron.", "en", "NoLogin", ValidationErrorType.Client, this);
				return;
			}

			if (!LastLogin.TryGetFieldValue("RemoteEndPoint", out object Obj2) || !(Obj2 is string RemoteEndPoint))
			{
				Application.ReportError("No login registered on Neuron.", "en", "NoLogin", ValidationErrorType.Client, this);
				return;
			}

			if (string.IsNullOrEmpty(Application.PersonalInformation.Country))
			{
				Application.ReportError("Application does not contain country information.", "en", "MissingCountry", ValidationErrorType.Client, this);
				return;
			}

			if (Application.PersonalInformation.Country.Length != 2)
			{
				Application.ClaimInvalid("COUNTRY", "Service not available in your country.", "en", "CountryNotSupported", this);
				return;
			}

			Dictionary<string, object> Request = new Dictionary<string, object>()
			{
				{ "RemoteEndPoint", RemoteEndPoint }
			};

			if (!string.IsNullOrEmpty(Application.PersonalInformation.EMail))
				Request["EMail"] = Application.PersonalInformation.EMail;

			if (!string.IsNullOrEmpty(Application.PersonalInformation.Phone))
				Request["Nr"] = Application.PersonalInformation.Phone;

			if (!string.IsNullOrEmpty(Application.PersonalInformation.Country))
				Request["Country"] = Application.PersonalInformation.Country;

			try
			{
				ContentResponse Content = await InternetContent.PostAsync(new Uri("https://" + onboardingNeuron + "/ID/ValidateOnboarding.ws"), Request,
					Gateway.Certificate, 10000, new KeyValuePair<string, string>("Accept", "application/json"));
				Content.AssertOk();

				if (!(Content.Decoded is bool Result))
				{
					Application.ReportError("Unexpected response received from onboarding server.", 
						"en", "UnexpectedOnboardingServer", ValidationErrorType.Server, this);
					return;
				}

				if (Result)
				{
					Application.ClaimValid("EMAIL", this);
					Application.ClaimValid("PHONE", this);
					Application.ClaimValid("COUNTRY", this);
				}
				else
				{
					Application.ClaimInvalid("EMAIL", "EMail or Phone Number invalid.", "en", "EMailOrPhoneInvalid", this);
					Application.ClaimInvalid("PHONE", "EMail or Phone Number invalid.", "en", "EMailOrPhoneInvalid", this);
					return;
				}
			}
			catch (Exception ex)
			{
				Application.ReportError(ex.Message, "en", null, ValidationErrorType.Server, this);
				return;
			}

			try
			{
				StringBuilder sb = new StringBuilder();

				sb.Append("Account:=Waher.Service.IoTBroker.XmppServerModule.GetAccountAsync(");
				sb.Append(Expression.ToExpressionString(AccountName));
				sb.AppendLine(");");

				if (!string.IsNullOrEmpty(Application.PersonalInformation.EMail))
				{
					sb.Append("Account.EMail:=");
					sb.Append(Expression.ToExpressionString(Application.PersonalInformation.EMail));
					sb.AppendLine(";");
					sb.AppendLine("Account.EMailVerified:=NowUtc;");
				}

				if (!string.IsNullOrEmpty(Application.PersonalInformation.Phone))
				{
					sb.Append("Account.PhoneNr:=");
					sb.Append(Expression.ToExpressionString(Application.PersonalInformation.Phone));
					sb.AppendLine(";");
					sb.AppendLine("Account.PhoneNrVerified:=NowUtc;");
				}

				sb.AppendLine("UpdateObject(Account)");

				await Expression.EvalAsync(sb.ToString(), new Variables());
			}
			catch (Exception ex)
			{
				Log.Critical(ex);
				Application.ReportError(ex.Message, "en", null, ValidationErrorType.Server, this);
			}
		}

		#endregion
	}
}
