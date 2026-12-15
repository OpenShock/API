import {
  CodeDisplay,
  CtaButton,
  Greeting,
  Layout,
  Paragraph,
  RawLinkFallback,
  SecurityNotice,
  Signoff,
} from './_lib/components.tsx';

export interface AccountActivationProps {
  'To.Name': string;
  ActivationCode: string;
  ActivationLink: string;
}

export const subject = 'Your OpenShock activation code';

export const sampleProps: AccountActivationProps = {
  'To.Name': 'shockee',
  ActivationCode: 'ABCD-1234',
  ActivationLink: 'https://openshock.app/activate#id=preview&code=ABCD-1234',
};

export function AccountActivation(props: AccountActivationProps) {
  return (
    <Layout
      heading="Activate your account"
      preview="One last step: enter this code to activate your new OpenShock account."
    >
      <Greeting name={props['To.Name']} />
      <Paragraph>
        Thanks for signing up! Enter this code on the page where you signed up
        to finish setting up your OpenShock account.
      </Paragraph>
      <CodeDisplay>{props.ActivationCode}</CodeDisplay>
      <Paragraph>
        Reading this on the same device? The button activates your account
        straight away. On any other device it only shows the code again.
      </Paragraph>
      <CtaButton href={props.ActivationLink}>Activate account</CtaButton>
      <RawLinkFallback href={props.ActivationLink} />
      <Paragraph>
        The code is valid for one hour. If you closed the page, sign in with
        what you signed up with and you will be asked for it.
      </Paragraph>
      <SecurityNotice>
        If you did not sign up for OpenShock, you can safely ignore this email
        and should not share this code with anyone. No account will be created
        without it.
      </SecurityNotice>
      <Signoff />
    </Layout>
  );
}

export default function Preview_AccountActivation() {
  return <AccountActivation {...sampleProps} />;
}
