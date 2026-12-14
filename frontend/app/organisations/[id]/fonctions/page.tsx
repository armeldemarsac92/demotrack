import { FunctionsPage, type FunctionsPageProps } from "@/components/functions-page";

export const metadata = { title: "Fonctions documentées" };

export default function OrganizationCareersPage(props: FunctionsPageProps) {
  return <FunctionsPage {...props} kind="organization" />;
}
