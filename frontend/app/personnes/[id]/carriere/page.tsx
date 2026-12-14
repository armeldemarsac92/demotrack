import { FunctionsPage, type FunctionsPageProps } from "@/components/functions-page";

export const metadata = { title: "Chronologie des fonctions" };

export default function CareerPage(props: FunctionsPageProps) {
  return <FunctionsPage {...props} kind="person" />;
}
