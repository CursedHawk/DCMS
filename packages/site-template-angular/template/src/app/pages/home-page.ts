import { Component } from '@angular/core';
import { collections } from '../../api';
import { site } from '../../site';
import { Latest } from '../components/latest';

@Component({
  selector: 'app-home-page',
  imports: [Latest],
  templateUrl: './home-page.html',
})
export class HomePage {
  protected readonly site = site;
  protected readonly collections = collections;
}
