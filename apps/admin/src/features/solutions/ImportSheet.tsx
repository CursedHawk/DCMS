import { useTranslation } from 'react-i18next';
import { Sheet, SheetBody, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@dcms/ui';
import type { Environment } from '../environments/api';
import { ImportPackage } from '../environments/PackagesPanel';

/** Importing a solution package, beside the list it lands in. */
export function ImportSheet({ here, all, onClose }: { here: Environment; all: Environment[]; onClose: () => void }) {
  const { t } = useTranslation();
  return (
    <Sheet open onOpenChange={(open) => !open && onClose()}>
      <SheetContent side="right" width="w-full sm:w-[40rem]">
        <SheetHeader>
          <SheetTitle>{t('solutions.import')}</SheetTitle>
          <SheetDescription>{t('solutions.importHint')}</SheetDescription>
        </SheetHeader>
        <SheetBody>
          <ImportPackage here={here} all={all} />
        </SheetBody>
      </SheetContent>
    </Sheet>
  );
}
