import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/update_check.dart';

void main() {
  test('version comparison', () {
    expect(PhoneUpdate.isNewer('1.6.9', '1.6.8'), isTrue);
    expect(PhoneUpdate.isNewer('1.6.10', '1.6.9'), isTrue); // numbers, not text
    expect(PhoneUpdate.isNewer('1.7.0', '1.6.12'), isTrue);
    expect(PhoneUpdate.isNewer('1.6.8', '1.6.8'), isFalse);
    expect(PhoneUpdate.isNewer('1.6.7', '1.6.8'), isFalse);
    expect(PhoneUpdate.isNewer('1.6.9', '1.6.8+57'), isTrue);
    expect(PhoneUpdate.isNewer('1.6.8', ''), isTrue);
  });
}
