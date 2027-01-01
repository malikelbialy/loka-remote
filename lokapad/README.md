# LokaPad

لوحة تحكم اللابتوب من الآيباد ميني (iOS 9)، وصفحة زراير ألعاب بالسحب يمين.

- الصفحة: https://malikelbialy.github.io/loka-remote/lokapad/
- `agent/`: برنامج صغير على ويندوز (PowerShell، من غير بايثون) بينفذ الأوامر. بيتسطّب بسطر واحد:
  `irm https://malikelbialy.github.io/loka-remote/lokapad/install.ps1 | iex`
- الأوامر بتعدّي من Firebase Realtime Database بتاعك، أو مباشرة على الواي فاي (بورت 8765، أسرع للألعاب).
- `database.rules.json`: القواعد اللي تتحط في Firebase.
- `test/`: اختبار كامل على ويندوز حقيقي وعلى مقاس الآيباد في GitHub Actions.

## الأمان

مفيش أي سر في الريبو ده. كود الغرفة (32 حرف) بيتعمل على اللابتوب، وبيوصل للآيباد بكود ربط من 8 حروف بيشتغل مرة واحدة ولمدة 10 دقايق.
زراير الكيبورد محصورة في قايمة ثابتة، والمفتاح المضغوط بيتساب لوحده لو الآيباد سكت 2.5 ثانية.

Built with ❤ by programmer Malik El-Bialy
